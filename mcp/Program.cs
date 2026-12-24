using System.Text;
using System.Text.Json;

// Minimal MCP server over stdio (newline-delimited JSON-RPC 2.0) exposing one
// tool: ask_user. The model calls it, the call blocks while the question sits
// in the tag island, and the button the user clicks comes back as tool text.
//
// Deliberately dependency-free so it builds and ships with the repo:
//   dotnet build mcp/TagMcp.csproj -c Release
// Register in your MCP config as:  dotnet <path>/tagmcp.dll

const string Version = "1.0.0";
const string ProtocolVersion = "2025-06-18";
string endpointFile = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "tag", "endpoint.json");

async Task SendAsync(object msg)
{
    Console.Out.WriteLine(JsonSerializer.Serialize(msg));
    await Console.Out.FlushAsync();
}

Task ReplyAsync(JsonElement id, object? result = null, object? error = null)
{
    // JSON-RPC: exactly one of result / error.
    var msg = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id.Clone() };
    if (error != null) msg["error"] = error;
    else msg["result"] = result ?? new Dictionary<string, object?>();
    return SendAsync(msg);
}

string? Str(JsonElement obj, string name) =>
    obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) &&
    v.ValueKind == JsonValueKind.String ? v.GetString() : null;

// ---- tool: ask_user ------------------------------------------------------
async Task<object?> AskUserAsync(JsonElement args)
{
    string message = Str(args, "message") ?? "";
    if (message.Trim().Length == 0)
        return new Dictionary<string, object?>
        {
            ["content"] = new object[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = "error: 'message' is required" } },
            ["isError"] = true,
        };

    string title = Str(args, "title") ?? "Permission needed";

    var labels = new List<string>();
    if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("actions", out var act) &&
        act.ValueKind == JsonValueKind.Array)
        foreach (var a in act.EnumerateArray())
            if (a.ValueKind == JsonValueKind.String && labels.Count < 4 && !string.IsNullOrWhiteSpace(a.GetString()))
                labels.Add(a.GetString()!.Trim());
    if (labels.Count == 0) { labels.Add("Allow"); labels.Add("Deny"); }

    int timeoutS = 60;
    if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("timeout_s", out var t) &&
        t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int ts))
        timeoutS = Math.Clamp(ts, 5, 600);

    string body = JsonSerializer.Serialize(new
    {
        app = "OpenCode",
        title,
        message,
        actions = labels.Select((l, i) => new { id = "a" + (i + 1), label = l }).ToArray(),
        timeoutMs = timeoutS * 1000,
    });

    string action;
    try
    {
        if (!File.Exists(endpointFile))
            return Unavailable();

        var ep = JsonDocument.Parse(await File.ReadAllTextAsync(endpointFile)).RootElement;
        int port = ep.GetProperty("port").GetInt32();
        string token = ep.GetProperty("token").GetString() ?? "";

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
        { Timeout = TimeSpan.FromMilliseconds(timeoutS * 1000 + 15000) };
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        using var resp = await http.PostAsync(
            new Uri($"http://127.0.0.1:{port}/ask"),
            new StringContent(body, Encoding.UTF8, "application/json"));

        if (!resp.IsSuccessStatusCode)
            return Unavailable();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        action = doc.RootElement.TryGetProperty("action", out var a2) ? a2.GetString() ?? "cancelled" : "cancelled";
    }
    catch
    {
        // tag not running, or it went away mid-question: the caller falls back
        // to its own terminal prompt.
        return Unavailable();
    }

    // "unavailable" tells the model to stop waiting on the island.
    bool failed = action == "unavailable";
    return new Dictionary<string, object?>
    {
        ["content"] = new object[]
        {
            new Dictionary<string, object?> { ["type"] = "text", ["text"] = action },
        },
        ["isError"] = failed,
    };

    static object Unavailable() => new Dictionary<string, object?>
    {
        ["content"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = "unavailable: the tag island is not running or CLI prompts are off - " +
                           "ask the user directly in your terminal instead of retrying.",
            },
        },
        ["isError"] = true,
    };
}

// ---- tool list -----------------------------------------------------------
var tools = new object[]
{
    new Dictionary<string, object?>
    {
        ["name"] = "ask_user",
        ["description"] =
            "Ask the user a question. Shows it as a popup on the tag island and blocks until " +
            "they click an answer (or it times out). Returns the chosen action, e.g. \"allow\" " +
            "or \"deny\". If the result starts with \"unavailable\", the island is not showing " +
            "prompts: ask in the terminal instead.",
        ["inputSchema"] = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["message"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "The question to show the user." },
                ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Short headline. Default: Permission needed." },
                ["actions"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["items"] = new Dictionary<string, object?> { ["type"] = "string" },
                    ["description"] = "Button labels, max 4. Default: [Allow, Deny].",
                },
                ["timeout_s"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Seconds to wait for an answer, 5-600. Default 60." },
            },
            ["required"] = new object[] { "message" },
        },
    },
};

// ---- stdio loop ----------------------------------------------------------
string? line;
while ((line = await Console.In.ReadLineAsync()) != null)
{
    if (string.IsNullOrWhiteSpace(line)) continue;

    JsonDocument req;
    try { req = JsonDocument.Parse(line); }
    catch { continue; }

    using (req)
    {
        var root = req.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("method", out var mEl))
            continue;
        string method = mEl.GetString() ?? "";

        // Notifications carry no id (or a null one): never answer those.
        JsonElement idEl = default;
        bool hasId = root.TryGetProperty("id", out idEl);
        if (!hasId || idEl.ValueKind == JsonValueKind.Null) continue;

        if (method.StartsWith("notifications/")) continue;

        if (method == "initialize")
        {
            string clientVersion = ProtocolVersion;
            if (root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object &&
                p.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
                clientVersion = pv.GetString() ?? ProtocolVersion;

            await ReplyAsync(idEl, new Dictionary<string, object?>
            {
                ["protocolVersion"] = clientVersion,
                ["capabilities"] = new Dictionary<string, object?> { ["tools"] = new Dictionary<string, object?>() },
                ["serverInfo"] = new Dictionary<string, object?> { ["name"] = "tag-island", ["version"] = Version },
            });
            continue;
        }

        if (method == "ping") { await ReplyAsync(idEl, new Dictionary<string, object?>()); continue; }

        if (method == "tools/list")
        {
            await ReplyAsync(idEl, new Dictionary<string, object?> { ["tools"] = tools });
            continue;
        }

        if (method == "tools/call")
        {
            JsonElement cp = default;
            if (root.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object) cp = pEl;
            string? name = cp.ValueKind == JsonValueKind.Object ? Str(cp, "name") : null;
            if (name != "ask_user")
            {
                await ReplyAsync(idEl, error: new Dictionary<string, object?>
                { ["code"] = -32602, ["message"] = $"Unknown tool: {name}" });
                continue;
            }
            JsonElement toolArgs = default;
            if (cp.ValueKind == JsonValueKind.Object && cp.TryGetProperty("arguments", out var ar))
                toolArgs = ar.Clone();
            object? result;
            try { result = await AskUserAsync(toolArgs); }
            catch (Exception ex)
            {
                result = new Dictionary<string, object?>
                {
                    ["content"] = new object[]
                    {
                        new Dictionary<string, object?> { ["type"] = "text", ["text"] = "error: " + ex.Message },
                    },
                    ["isError"] = true,
                };
            }
            await ReplyAsync(idEl, result);
            continue;
        }

        await ReplyAsync(idEl, error: new Dictionary<string, object?>
        { ["code"] = -32601, ["message"] = $"Method not found: {method}" });
    }
}

return;
