using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace tag;

public record PromptAction(string Id, string Label);

public record PromptRequest(
    string Id, string App, string Title, string Message,
    PromptAction[] Actions, DateTime ExpiresUtc);

/// <summary>Local-only HTTP endpoint so an external tool (OpenCode, a script,
/// anything) can push a question into the island and block until the user
/// clicks an answer.
///
/// Contract:
///   POST /ask            - blocks, replies {"action":"allow"} etc.
///   POST /ask?wait=0     - enqueues and replies {"queued":true} at once
///   GET  /health         - {"pid":..,"port":..,"version":".."}
///
/// Only 127.0.0.1, only with the per-launch bearer token written to
/// endpoint.json, and any request carrying an Origin header is refused so a
/// web page can't drive-by prompt you.</summary>
public static class PromptServer
{
    /// <summary>Raised (possibly off the UI thread) when a prompt reaches the
    /// front of the queue and should be displayed.</summary>
    public static event Action<PromptRequest>? Arrived;

    /// <summary>Raised when a prompt leaves the screen: answered, timed out or
    /// cancelled. Argument is the prompt id.</summary>
    public static event Action<string>? Finished;

    public static bool Running { get; private set; }
    public static int Port { get; private set; }
    public static string EndpointFile { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "tag", "endpoint.json");

    private static string token = "";
    private static TcpListener? listener;
    private static CancellationTokenSource? life;

    private sealed class Pending
    {
        public PromptRequest Req = null!;
        public TaskCompletionSource<string> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource? Timer;
    }

    private static readonly object gate = new();
    private static readonly Dictionary<string, Pending> live = new();
    private static readonly Queue<string> standby = new(); // ids waiting for the screen
    private static string? showing;
    private static int rateCount;
    private static DateTime rateWindow = DateTime.MinValue;

    private const int MaxQueue = 8;
    private const int MaxPerMinute = 20;

    public static void Start()
    {
        if (Running) return;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        catch (Exception ex) { Dbg.Log("prompt server start failed: " + ex.Message); return; }

        token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        life = new CancellationTokenSource();
        Running = true;
        _ = AcceptLoop(life.Token);
        WriteEndpoint();
        Dbg.Log($"prompt server listening on 127.0.0.1:{Port}");
    }

    public static void Stop()
    {
        if (!Running) return;
        Running = false;
        try { life?.Cancel(); listener?.Stop(); } catch { }
        life?.Dispose(); life = null; listener = null;
        CancelAll("cancelled");
        try { if (File.Exists(EndpointFile)) File.Delete(EndpointFile); } catch { }
        Dbg.Log("prompt server stopped");
    }

    private static void WriteEndpoint()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(EndpointFile)!);
            File.WriteAllText(EndpointFile, JsonSerializer.Serialize(new
            {
                pid = Process.GetCurrentProcess().Id,
                port = Port,
                token,
                version = "1.0.0",
            }));
        }
        catch (Exception ex) { Dbg.Log("endpoint write failed: " + ex.Message); }
    }

    // ---- public control surface (UI thread) ----

    /// <summary>Answers the prompt and releases the waiting caller.</summary>
    public static void Complete(string id, string action)
    {
        Pending? p; string? nextId = null; PromptRequest? nextReq = null;
        lock (gate)
        {
            if (!live.TryGetValue(id, out p)) return;
            live.Remove(id);
            if (showing == id)
            {
                showing = null;
                nextId = TakeNext();
                // TakeNext pulls the next waiter: it becomes the one on screen,
                // otherwise it would sit in standby until it timed out.
                if (nextId != null)
                {
                    showing = nextId;
                    nextReq = live[nextId].Req;
                }
            }
        }
        Dbg.Log($"prompt complete id={Short(id)} showingAfter={showing ?? "<none>"} next={nextId ?? "<none>"}");
        p.Timer?.Cancel();
        p.Tcs.TrySetResult(action);
        Finished?.Invoke(id);
        if (nextId != null && nextReq != null) Arrived?.Invoke(nextReq);
    }

    /// <summary>Fails every outstanding prompt (island disabled, app exiting).</summary>
    public static void CancelAll(string action = "cancelled")
    {
        List<Pending> all;
        lock (gate)
        {
            all = live.Values.ToList();
            live.Clear(); standby.Clear();
            showing = null;
        }
        foreach (var p in all) { p.Timer?.Cancel(); p.Tcs.TrySetResult(action); }
        // Nothing can be left on screen after a cancel-all.
        foreach (var p in all) Finished?.Invoke(p.Req.Id);
    }

    // ---- http ----

    private static async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await listener!.AcceptTcpClientAsync(); }
            catch { break; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(c, ct); }
                catch { try { c.Dispose(); } catch { } }
            }, ct);
        }
    }

    private static async Task HandleAsync(TcpClient c, CancellationToken ct)
    {
        using (c)
        {
            c.ReceiveTimeout = 20000; c.SendTimeout = 20000;
            var s = c.GetStream();
            var head = new MemoryStream();
            var buf = new byte[8192];
            int cut = -1;
            while (cut < 0)
            {
                int n = await s.ReadAsync(buf, ct);
                if (n == 0) return;
                head.Write(buf, 0, n);
                if (head.Length > 32768) { await Reply(s, 431, Err("headers_too_large")); return; }
                cut = IndexOf(head.ToArray(), "\r\n\r\n"u8);
            }
            var all = head.ToArray();
            string headerText = Encoding.ASCII.GetString(all, 0, cut + 4);
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var parts = lines[0].Split(' ');
            if (parts.Length < 2) { await Reply(s, 400, Err("bad_request")); return; }
            string method = parts[0], target = parts[1];

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }

            int contentLength = 0;
            if (headers.TryGetValue("content-length", out var cl)) int.TryParse(cl, out contentLength);
            contentLength = Math.Min(contentLength, 16384);

            int already = all.Length - (cut + 4);
            var body = new byte[Math.Max(0, contentLength)];
            if (already > 0) Array.Copy(all, cut + 4, body, 0, Math.Min(already, body.Length));
            int got = Math.Min(already, body.Length);
            while (got < body.Length)
            {
                int n = await s.ReadAsync(body, got, body.Length - got, ct);
                if (n == 0) break;
                got += n;
            }
            string bodyText = Encoding.UTF8.GetString(body, 0, got);

            string path = target;
            bool wait = true;
            int q = target.IndexOf('?');
            if (q >= 0)
            {
                path = target[..q];
                foreach (var kv in target[(q + 1)..].Split('&'))
                    if (kv == "wait=0") wait = false;
            }

            if (method == "GET" && path == "/health")
            {
                await Reply(s, 200, JsonSerializer.Serialize(new { pid = Process.GetCurrentProcess().Id, port = Port, version = "1.0.0" }));
                return;
            }
            if (method != "POST" || path != "/ask") { await Reply(s, 404, Err("not_found")); return; }

            // Browser drive-by protection: a cross-origin page can POST to
            // localhost, but it cannot set a custom Authorization header on a
            // simple request - and we refuse Origins outright anyway.
            if (headers.ContainsKey("origin")) { await Reply(s, 403, Err("origin_forbidden")); return; }
            if (!headers.TryGetValue("authorization", out var auth) ||
                !string.Equals(auth, "Bearer " + token, StringComparison.Ordinal))
            { await Reply(s, 403, Err("forbidden")); return; }
            if (!SettingsStore.Current.PromptsEnabled || !SettingsStore.Current.IslandEnabled)
            { await Reply(s, 409, JsonSerializer.Serialize(new { action = "unavailable" })); return; }

            AskBody? bodyObj = null;
            try { bodyObj = JsonSerializer.Deserialize<AskBody>(bodyText, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
            catch { }
            if (bodyObj == null) { await Reply(s, 400, Err("bad_json")); return; }

            // rate limit + queue cap (checked under the lock, replied outside:
            // awaiting inside a lock is not allowed)
            string? reject = null;
            lock (gate)
            {
                if (DateTime.UtcNow - rateWindow > TimeSpan.FromSeconds(60)) { rateWindow = DateTime.UtcNow; rateCount = 0; }
                if (++rateCount > MaxPerMinute) reject = "rate_limited";
                else if (live.Count >= MaxQueue) reject = "queue_full";
            }
            if (reject == "rate_limited") { await Reply(s, 429, Err(reject)); return; }
            if (reject == "queue_full") { await Reply(s, 429, Err(reject)); return; }

            int timeoutMs = bodyObj.timeoutMs ?? SettingsStore.Current.PromptTimeoutSeconds * 1000;
            timeoutMs = Math.Clamp(timeoutMs, 5000, 600000);

            var req = BuildRequest(bodyObj, timeoutMs);
            var p = new Pending { Req = req };
            bool front;
            lock (gate)
            {
                live[req.Id] = p;
                front = showing == null;
                if (front) showing = req.Id;
                else standby.Enqueue(req.Id);
            }
            Dbg.Log($"prompt posted id={Short(req.Id)} front={front} live={CountLive()} standby={CountStandby()} showing={Short(showing)}");
            p.Timer = new CancellationTokenSource();
            var timerToken = p.Timer.Token;
            _ = Task.Delay(timeoutMs, timerToken).ContinueWith(t =>
            {
                if (!t.IsCanceled) Complete(req.Id, "timeout");
            }, TaskScheduler.Default);

            if (front) Arrived?.Invoke(req);

            if (!wait) { await Reply(s, 200, JsonSerializer.Serialize(new { queued = true })); return; }

            string action = await p.Tcs.Task;
            await Reply(s, 200, JsonSerializer.Serialize(new { action }));
        }
    }

    private static string Short(string? id) => id == null ? "<none>" : id[..8];

    private static int CountLive() { lock (gate) { return live.Count; } }
    private static int CountStandby() { lock (gate) { return standby.Count; } }

    private static string? TakeNext()
    {
        while (standby.Count > 0)
        {
            string id = standby.Dequeue();
            if (live.ContainsKey(id)) return id;
        }
        return null;
    }

    private static PromptRequest BuildRequest(AskBody b, int timeoutMs)
    {
        string app = Trunc(string.IsNullOrWhiteSpace(b.app) ? "CLI" : b.app, 40);
        string title = Trunc(string.IsNullOrWhiteSpace(b.title) ? "Permission needed" : b.title, 120);
        string message = Trunc(string.IsNullOrWhiteSpace(b.message) ? "(no message)" : b.message, 500);

        var actions = new List<PromptAction>();
        if (b.actions != null)
            foreach (var a in b.actions.Take(4))
            {
                if (a == null) continue;
                string id = SanitizeId(string.IsNullOrWhiteSpace(a.id) ? a.label ?? "ok" : a.id!);
                string label = Trunc(string.IsNullOrWhiteSpace(a.label) ? id : a.label!, 24);
                if (id.Length == 0 || actions.Any(x => x.Id == id)) continue;
                actions.Add(new PromptAction(id, label));
            }
        if (actions.Count == 0)
        {
            actions.Add(new PromptAction("allow", "Allow"));
            actions.Add(new PromptAction("deny", "Deny"));
        }

        return new PromptRequest(Guid.NewGuid().ToString("N"), app, title, message,
            actions.ToArray(), DateTime.UtcNow.AddMilliseconds(timeoutMs));
    }

    private static string SanitizeId(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s.Trim().ToLowerInvariant())
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
        return sb.ToString(0, Math.Min(sb.Length, 24));
    }

    private static string Trunc(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    private sealed class AskBody
    {
        public string? app { get; set; }
        public string? title { get; set; }
        public string? message { get; set; }
        public AskAction[]? actions { get; set; }
        public int? timeoutMs { get; set; }
    }

    private sealed class AskAction
    {
        public string? id { get; set; }
        public string? label { get; set; }
    }

    private static string Err(string e) => JsonSerializer.Serialize(new { error = e });

    private static async Task Reply(NetworkStream s, int status, string json)
    {
        string reason = status switch
        {
            200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found",
            409 => "Conflict", 429 => "Too Many Requests", 431 => "Request Header Fields Too Large",
            _ => "Error",
        };
        var body = Encoding.UTF8.GetBytes(json);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await s.WriteAsync(head, 0, head.Length);
        await s.WriteAsync(body, 0, body.Length);
        await s.FlushAsync();
    }

    private static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }
}
