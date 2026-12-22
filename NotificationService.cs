using System.Text.RegularExpressions;
using System.Windows.Automation;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace DynIsland;

public record IslandNotification(string AppName, string Title, string Body, DateTime Time);

public sealed class NotificationService : IDisposable
{
    public event Action<IslandNotification>? Arrived;

    private string lastKey = "";
    private DateTime lastAt = DateTime.MinValue;
    private readonly CancellationTokenSource stop = new();
    private UserNotificationListener? listener;
    private bool started;
    private readonly object visibilityGate = new();
    private volatile bool visible;
    private bool watching;
    private UserNotificationListener? pollingSource;
    private CancellationTokenSource? polling;

    // Only an open island displays Windows notifications. Release the UIA worker
    // and stop history reads entirely between popup sessions.
    public bool Visible
    {
        get => visible;
        set
        {
            lock (visibilityGate)
            {
                if (visible == value) return;
                visible = value;
                if (value) EnsureWatcher();
                Monitor.PulseAll(visibilityGate);
            }
            UpdatePolling();
        }
    }

    private void UpdatePolling()
    {
        polling?.Cancel();
        polling?.Dispose();
        polling = null;
        if (Visible && pollingSource is { } source && !stop.IsCancellationRequested)
        {
            polling = new CancellationTokenSource();
            var token = polling.Token;
            _ = Task.Run(() => PollLoop(source, token), token);
        }
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        lock (visibilityGate) Monitor.PulseAll(visibilityGate);
        UpdatePolling();
        if (listener != null)
        {
            try { listener.NotificationChanged -= OnChanged; }
            catch (Exception ex) { Dbg.Log("notification unsubscribe failed: " + ex.Message); }
        }
        Arrived = null;
    }

    public async Task StartAsync()
    {
        if (started || stop.IsCancellationRequested) return;
        started = true;

        // Path 1 (best effort): official API. Requires package identity +
        // userNotificationListener capability, so it silently fails for a plain
        // unpackaged exe — the UIA watcher below is the real workhorse.
        try
        {
            var source = UserNotificationListener.Current;
            var access = await source.RequestAccessAsync();
            if (stop.IsCancellationRequested) return;
            Dbg.Log($"UserNotificationListener access={access}");
            if (access == UserNotificationListenerAccessStatus.Allowed)
            {
                try { source.NotificationChanged += OnChanged; listener = source; }
                catch (Exception ex)
                {
                    Dbg.Log("event subscribe failed, using poll fallback: " + ex.ToString().Split('\n')[0]);
                    pollingSource = source;
                    UpdatePolling();
                }
            }
        }
        catch (Exception ex) { Dbg.Log("UserNotificationListener failed: " + ex.ToString()); }

        lock (visibilityGate) EnsureWatcher();
    }

    // Called under visibilityGate. Do not hold a worker thread, UI Automation
    // subscriptions or a window scan timer while the island is hidden.
    private void EnsureWatcher()
    {
        if (!started || watching || !Visible || stop.IsCancellationRequested) return;
        watching = true;
        _ = Task.Factory.StartNew(WatchToasts, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    // ---------- Path 1: UserNotificationListener ----------
    private readonly HashSet<uint> seen = new();
    private readonly object gate = new();

    private void OnChanged(UserNotificationListener sender, UserNotificationChangedEventArgs e)
    {
        try
        {
            if (!Visible || stop.IsCancellationRequested || e.ChangeKind != UserNotificationChangedKind.Added) return;
            var n = sender.GetNotification(e.UserNotificationId);
            if (n == null) return;
            lock (gate)
            {
                if (!seen.Add(n.Id)) return;
                if (seen.Count > 200) seen.Clear();
            }
            ParseAndEmit(n);
        }
        catch { }
    }

    // ---------- Path 1b: poll fallback (event subscription needs package identity) ----------
    private async Task PollLoop(UserNotificationListener listener, CancellationToken token)
    {
        bool baselined = false;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (baselined) await Task.Delay(3000, token);
                IReadOnlyList<UserNotification> list;
                try { list = await listener.GetNotificationsAsync(NotificationKinds.Toast); }
                catch (Exception ex) { Dbg.Log("poll query failed: " + ex.ToString().Split('\n')[0]); return; }
                int fresh = 0;
                foreach (var n in list)
                {
                    if (token.IsCancellationRequested) return;
                    bool dup;
                    lock (gate)
                    {
                        dup = !seen.Add(n.Id);
                        if (seen.Count > 500) seen.Clear();
                    }
                    if (dup) continue;
                    if (!Visible || !baselined) continue; // first pass: baseline, don't dump history
                    fresh++;
                    ParseAndEmit(n);
                }
                baselined = true;
                if (fresh > 0) Dbg.Log($"poll: {list.Count} total, {fresh} new");
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Dbg.Log("poll loop: " + ex.ToString().Split('\n')[0]); return; }
        }
    }

    private void ParseAndEmit(UserNotification n)
    {
        try
        {
            string title = "", body = "";
            try
            {
                var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding != null)
                {
                    var texts = binding.GetTextElements().Select(t => t.Text ?? "").Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
                    if (texts.Count > 0) title = texts[0];
                    if (texts.Count > 1) body = string.Join("  ·  ", texts.Skip(1));
                }
            }
            catch { }
            string app = "Notification";
            try { app = n.AppInfo?.DisplayInfo?.DisplayName ?? app; } catch { }
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body)) return;
            if (app.Contains("DynIsland", StringComparison.OrdinalIgnoreCase)) return;
            Emit(app, title, body);
        }
        catch { }
    }
    // ---------- Path 2: UI Automation toast watcher ----------
    private void WatchToasts()
    {
        // UI Automation requires subscription and removal on the same MTA thread.
        var opened = new AutomationEventHandler(OnWindowOpened);
        var changed = new StructureChangedEventHandler(OnWindowOpened);
        try
        {
            try
            {
                var root = AutomationElement.RootElement;
                Automation.AddAutomationEventHandler(WindowPattern.WindowOpenedEvent, root, TreeScope.Children, opened);
                Automation.AddStructureChangedEventHandler(root, TreeScope.Children, changed);
            }
            catch (Exception ex) { Dbg.Log("uia watchers failed: " + ex.Message); }

            while (!stop.IsCancellationRequested)
            {
                lock (visibilityGate)
                {
                    if (!Visible || stop.IsCancellationRequested) break;
                    if (Monitor.Wait(visibilityGate, 1200)) continue;
                }
                if (Visible && !stop.IsCancellationRequested) ScanTopLevel();
            }
        }
        finally
        {
            try { Automation.RemoveAutomationEventHandler(WindowPattern.WindowOpenedEvent, AutomationElement.RootElement, opened); }
            catch { }
            try { Automation.RemoveStructureChangedEventHandler(AutomationElement.RootElement, changed); }
            catch { }
            // A new popup may have opened while the old hooks were being removed.
            lock (visibilityGate)
            {
                watching = false;
                EnsureWatcher();
            }
        }
    }

    private void OnWindowOpened(object? sender, AutomationEventArgs e)
    {
        try
        {
            if (!Visible || stop.IsCancellationRequested || sender is not AutomationElement el) return;
            // Read on a worker thread after a beat: content populates just after open.
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(450, stop.Token); } catch (OperationCanceledException) { return; }
                TryReadToast(el);
            });
        }
        catch { }
    }

    /// <returns>true when the window yielded toast-shaped content (consumed).</returns>
    private bool TryReadToast(AutomationElement el)
    {
        try
        {
            if (!Visible || stop.IsCancellationRequested) return false;
            string cls;
            System.Windows.Rect rect;
            try
            {
                cls = el.Current.ClassName ?? "";
                rect = el.Current.BoundingRectangle;
            }
            catch { return false; } // window already gone

            // Toast popups are small borderless XAML windows. Win10 uses
            // CoreWindow; Win11 may host them in an Explorer XAML island.
            bool toastCls = cls == "Windows.UI.Core.CoreWindow"
                || cls.Contains("XamlExplorerHost", StringComparison.OrdinalIgnoreCase);
            if (!toastCls) return false;
            if (rect.Width < 150 || rect.Width > 650 || rect.Height < 40 || rect.Height > 550) return false;

            var texts = el.FindAll(TreeScope.Descendants, TextCondition)
                .Cast<AutomationElement>()
                .Select(a => { try { return (a.Current.Name ?? "").Trim(); } catch { return ""; } })
                .Where(t => t.Length > 0 && t.Length <= 300)
                .Distinct()
                .ToList();
            if (texts.Count < 2) return false;

            // Trailing timestamp ("10:42 AM", "now") is chrome, not content.
            if (IsTimestamp(texts[^1])) texts.RemoveAt(texts.Count - 1);
            if (texts.Count < 2) return false;

            string app = texts[0];
            string title = texts.Count > 1 ? texts[1] : "";
            string body = texts.Count > 2 ? string.Join("  ·  ", texts.Skip(2)) : "";
            if (app.Contains("DynIsland", StringComparison.OrdinalIgnoreCase)) return true;
            Emit(app, title, body);
            return true;
        }
        catch { return false; }
    }

    // ---------- Path 2b: snapshot poll — catches toasts the event watcher missed ----------
    private static readonly PropertyCondition TextCondition =
        new(AutomationElement.ControlTypeProperty, ControlType.Text);
    private readonly Dictionary<IntPtr, DateTime> toastHandles = new();
    private readonly List<IntPtr> winsBuf = new();
    private EnumWindowsProc? enumProc;
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc f, IntPtr p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>Snapshots top-level windows and reads any toast-shaped popup
    /// docked bottom-right (where Win10/11 show notification toasts).
    /// Geometry-first so it works whatever host class the shell uses.</summary>
    private void ScanTopLevel()
    {
        try
        {
            var wa = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea;
            if (wa == null) return;
            winsBuf.Clear();
            enumProc ??= (h, _) => { winsBuf.Add(h); return true; };
            EnumWindows(enumProc, IntPtr.Zero);
            foreach (var h in winsBuf)
            {
                try
                {
                    if (!Visible || stop.IsCancellationRequested) return;
                    if (!IsWindowVisible(h)) continue;
                    if (!GetWindowRect(h, out var r)) continue;
                    int w = r.Right - r.Left, hh = r.Bottom - r.Top;
                    if (w < 150 || w > 650 || hh < 40 || hh > 550) continue;
                    // Toasts dock bottom-right above the taskbar; ignore everything else.
                    if (r.Right < wa.Value.Right - 100) continue;
                    if (r.Bottom > wa.Value.Bottom + 10 || r.Bottom < wa.Value.Bottom - 800) continue;
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == (uint)Environment.ProcessId) continue; // our own island
                    lock (toastHandles)
                    {
                        if (toastHandles.TryGetValue(h, out var t) && (DateTime.UtcNow - t).TotalSeconds < 90) continue;
                    }
                    AutomationElement? el;
                    try { el = AutomationElement.FromHandle(h); }
                    catch { continue; }
                    if (el == null) continue;
                    if (TryReadToast(el))
                    {
                        lock (toastHandles)
                        {
                            toastHandles[h] = DateTime.UtcNow;
                            if (toastHandles.Count > 300) toastHandles.Clear();
                        }
                    }
                    // else: content not populated yet — retry on the next sweep.
                }
                catch { }
            }
        }
        catch { }
    }

    private static bool IsTimestamp(string t) =>
        t.Equals("now", StringComparison.OrdinalIgnoreCase) ||
        Regex.IsMatch(t, @"^\d{1,2}:\d{2}(\s?[AP]\.?M\.?)?$", RegexOptions.IgnoreCase);

    // ---------- shared emit with cross-source dedupe ----------
    private void Emit(string app, string title, string body)
    {
        if (!Visible || stop.IsCancellationRequested) return;
        app = Trunc(app.Trim(), 28);
        title = Trunc(title.Trim(), 80);
        body = Trunc(body.Trim(), 140);
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body)) return;
        string key = $"{app}|{title}|{body}";
        var now = DateTime.UtcNow;
        lock (gate)
        {
            if (key == lastKey && (now - lastAt).TotalSeconds < 4) return;
            lastKey = key; lastAt = now;
        }
        App.Current?.Dispatcher.BeginInvoke(() =>
            Arrived?.Invoke(new IslandNotification(app, title, body, DateTime.Now)));
    }

    private static string Trunc(string s, int n)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= n ? s : s[..(n - 1)] + "…";
    }
}
