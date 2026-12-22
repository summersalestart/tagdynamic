using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace DynIsland;

public record TrackInfo(string Title, string Artist, string AppId, TimeSpan Position, TimeSpan Duration, bool Playing, BitmapImage? Art, DateTime Stamp);

public class MediaService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? mgr;
    public event Action<TrackInfo?>? Changed;
    private System.Threading.Timer? poll, timeline;
    private int timelineQueued;
    private TrackInfo? previous;
    private bool metadataInvalid;
    private int pollSeconds;
    private readonly object gate = new();
    private bool running, pending, needMetadata;
    private volatile bool disposed;
    private bool started;

    public async Task StartAsync()
    {
        if (started || disposed) return; // idempotent: no restart, no extra push
        started = true;
        try { mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
        catch { started = false; return; }
        if (disposed || mgr == null) { started = false; mgr = null; return; }
        timeline = new System.Threading.Timer(_ =>
        {
            Interlocked.Exchange(ref timelineQueued, 0);
            RequestRead(false);
        });
        poll = new System.Threading.Timer(_ => RequestRead(true));
        SetPoll(30);
        mgr.SessionsChanged += OnSessionsChanged;
        mgr.CurrentSessionChanged += OnCurrentSessionChanged;
        RequestRead(true);
    }

    private void SetPoll(int seconds)
    {
        if (seconds == pollSeconds || disposed) return;
        poll?.Change(seconds * 1000, seconds * 1000);
        pollSeconds = seconds;
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager s, SessionsChangedEventArgs a) => RequestRead(true);
    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager s, CurrentSessionChangedEventArgs a) => RequestRead(true);

    private GlobalSystemMediaTransportControlsSession? current;
    private void HookSession(GlobalSystemMediaTransportControlsSession? s)
    {
        if (ReferenceEquals(current, s)) return; // same session: keep existing hooks
        UnhookCurrent();
        current = s;
        if (current != null)
        {
            current.MediaPropertiesChanged += OnMediaProp;
            current.PlaybackInfoChanged += OnPlayback;
            current.TimelinePropertiesChanged += OnTimeline;
        }
    }

    private void UnhookCurrent()
    {
        if (current == null) return;
        current.MediaPropertiesChanged -= OnMediaProp;
        current.PlaybackInfoChanged -= OnPlayback;
        current.TimelinePropertiesChanged -= OnTimeline;
    }

    private void OnMediaProp(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs a) => RequestRead(true);
    private void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs a) => RequestRead(false);
    private void OnTimeline(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs a)
    {
        // Some players report a position every frame. Sample the newest position
        // at most five times a second. Transport and track changes stay immediate.
        if (!disposed && Interlocked.Exchange(ref timelineQueued, 1) == 0)
            timeline?.Change(200, Timeout.Infinite);
    }

    // One reader owns the session hooks and cache. A burst of callbacks queues
    // at most one more pass. A timeline event cannot overwrite a metadata request.
    private void RequestRead(bool metadata)
    {
        lock (gate)
        {
            if (disposed) return;
            needMetadata |= metadata;
            pending = true;
            if (running) return;
            running = true;
        }
        _ = Task.Run(DrainAsync);
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            bool metadata;
            lock (gate)
            {
                if (disposed || !pending)
                {
                    running = false;
                    if (!disposed) return;
                    break;
                }
                metadata = needMetadata;
                pending = needMetadata = false;
            }
            try { await ReadAsync(metadata); }
            catch (Exception ex) { Dbg.Log(ex.GetType().Name); }
        }
        ReleaseSession();
    }

    private void ClearTrack()
    {
        if (previous == null) return;
        previous = null;
        if (!disposed) Changed?.Invoke(null);
    }

    private async Task ReadAsync(bool metadata)
    {
        var manager = mgr;
        if (manager == null || disposed) return;
        var session = manager.GetCurrentSession();
        bool switched = !ReferenceEquals(session, current);
        if (switched || metadata) metadataInvalid = true;
        HookSession(session);
        if (session == null)
        {
            SetPoll(30);
            ClearTrack();
            return;
        }

        var last = previous;
        bool playing = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        SetPoll(playing ? 3 : 15);
        string title, artist, appId;
        BitmapImage? art;
        if (metadataInvalid || last == null || playing != last.Playing)
        {
            var props = await session.TryGetMediaPropertiesAsync();
            if (disposed || !ReferenceEquals(manager.GetCurrentSession(), session)) return;
            title = props.Title ?? "";
            artist = props.Artist ?? "";
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
            {
                ClearTrack();
                return;
            }
            appId = session.SourceAppUserModelId;
            art = !switched && last?.Title == title && last.Artist == artist && last.AppId == appId ? last.Art : null;
            if (art == null && props.Thumbnail is { } thumbnail)
            {
                try
                {
                    using var input = await thumbnail.OpenReadAsync();
                    using var stream = input.AsStreamForRead();
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = 96;
                    image.StreamSource = stream;
                    image.EndInit();
                    image.Freeze();
                    art = image;
                }
                catch (Exception ex) { Dbg.Log(ex.GetType().Name); }
                if (disposed || !ReferenceEquals(manager.GetCurrentSession(), session)) return;
            }
        }
        else
        {
            title = last.Title;
            artist = last.Artist;
            appId = last.AppId;
            art = last.Art;
        }

        // Sample after thumbnail I/O so the reported position is fresh.
        var time = session.GetTimelineProperties();
        var position = time.Position;
        var duration = time.EndTime - time.StartTime;
        metadataInvalid = false;
        var stamp = DateTime.UtcNow;
        if (!switched && last != null && last.Playing == playing && last.Duration == duration &&
            last.Title == title && last.Artist == artist && last.AppId == appId && last.Art == art)
        {
            if (!playing && position == last.Position) return;
            // Preserve the three-second heartbeat for players with stalled timelines.
            if (playing && stamp - last.Stamp < TimeSpan.FromMilliseconds(200)
                && Math.Abs((position - last.Position).TotalSeconds) < 0.5) return;
        }
        previous = new TrackInfo(title, artist, appId, position, duration, playing, art, stamp);
        if (!disposed) Changed?.Invoke(previous);
    }

    public async Task ToggleAsync() { try { var s = mgr?.GetCurrentSession(); if (s != null) await s.TryTogglePlayPauseAsync(); } catch { } }
    public async Task NextAsync() { try { var s = mgr?.GetCurrentSession(); if (s != null) await s.TrySkipNextAsync(); } catch { } }
    public async Task PrevAsync() { try { var s = mgr?.GetCurrentSession(); if (s != null) await s.TrySkipPreviousAsync(); } catch { } }

    public void Dispose()
    {
        bool release;
        var manager = mgr;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            release = !running;
        }
        timeline?.Dispose();
        poll?.Dispose();
        Changed = null;
        try
        {
            if (manager != null)
            {
                manager.SessionsChanged -= OnSessionsChanged;
                manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            }
        }
        catch (Exception ex) { Dbg.Log(ex.GetType().Name); }
        if (release) ReleaseSession();
    }

    private void ReleaseSession()
    {
        try { UnhookCurrent(); } catch (Exception ex) { Dbg.Log(ex.GetType().Name); }
        current = null;
        previous = null;
        mgr = null;
    }

    public static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{(int)t.Minutes:00}:{(int)t.Seconds:00}" : $"{(int)t.Minutes}:{(int)t.Seconds:00}";
}
