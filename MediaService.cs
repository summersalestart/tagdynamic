using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Media.Imaging;
using Windows.Foundation;
using Windows.Media.Control;

namespace tag;

public record TrackInfo(string Title, string Artist, string AppId, TimeSpan Position, TimeSpan Duration, bool Playing, BitmapImage? Art, DateTime Stamp);

public class MediaService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? mgr;
    public event Action<TrackInfo?>? Changed;
    private System.Threading.Timer? poll;
    private string artKey = "";
    private BitmapImage? artCache;
    private bool started;
    private bool lastWasNull = true;
    private int pushing, pending;

    public async Task StartAsync()
    {
        if (started) return; // idempotent: no restart, no extra push
        started = true;
        try { mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
        catch { started = false; return; }
        if (mgr == null) { started = false; return; }
        mgr.SessionsChanged += OnSessionsChanged;
        mgr.CurrentSessionChanged += OnCurrentSessionChanged;
        HookSession(mgr.GetCurrentSession());
        // Backstop poll only; session events push updates on their own.
        poll = new System.Threading.Timer(_ => _ = PushAsync(), null, 3000, 3000);
        await PushAsync();
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager s, SessionsChangedEventArgs a) => _ = PushAsync();
    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager s, CurrentSessionChangedEventArgs a) => _ = PushAsync();

    private GlobalSystemMediaTransportControlsSession? current;
    private GlobalSystemMediaTransportControlsSession? closedSession;
    private void HookSession(GlobalSystemMediaTransportControlsSession? s)
    {
        if (ReferenceEquals(current, s)) return; // same session: keep existing hooks
        UnhookCurrent();
        current = s;
        if (current != null)
        {
            closedSession = null; // a live session replaces the remembered closed one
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

    private void OnMediaProp(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs a) => _ = PushAsync();
    private void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs a) => _ = PushAsync();
    private void OnTimeline(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs a) => _ = PushAsync();

    /// <summary>Coalesces overlapping pushes: at most one media read runs at a
    /// time, and events that arrive during a read trigger one follow-up read.</summary>
    private async Task PushAsync()
    {
        Interlocked.Exchange(ref pending, 1);
        if (Interlocked.Exchange(ref pushing, 1) == 1) return; // the active push reruns
        try
        {
            while (Interlocked.Exchange(ref pending, 0) == 1)
                await PushCoreAsync();
        }
        finally { Interlocked.Exchange(ref pushing, 0); }
    }

    private async Task PushCoreAsync()
    {
        try
        {
            if (mgr == null) return;
            var sess = mgr.GetCurrentSession();
            if (sess == null)
            {
                // No current session: remember the one that ended so a late
                // sample from the closing player cannot look like a new track.
                if (current != null) { closedSession = current; HookSession(null); }
                if (!lastWasNull) { lastWasNull = true; Changed?.Invoke(null); }
                return;
            }
            if (ReferenceEquals(sess, closedSession)) return; // stale session of a closed player
            HookSession(sess);
            // Sample playback state FIRST: artwork decoding below awaits I/O and
            // would otherwise make the position sample stale by the time we send it.
            var info = sess.GetPlaybackInfo();
            var time = sess.GetTimelineProperties();
            bool playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            TimeSpan pos = time.Position, dur = time.EndTime - time.StartTime;
            var props = await sess.TryGetMediaPropertiesAsync();
            // The player may have closed while we awaited its properties.
            if (!ReferenceEquals(mgr.GetCurrentSession(), sess)) return;
            string title = props.Title ?? "", artist = props.Artist ?? "";
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
            {
                if (!lastWasNull) { lastWasNull = true; Changed?.Invoke(null); }
                return;
            }
            BitmapImage? art = null;
            string key = $"{title}\0{artist}";
            try
            {
                // Decode artwork once per track; reusing the cached image also
                // avoids flicker from reassigning Image.Source every poll.
                if (props.Thumbnail != null && key != artKey)
                {
                    using var ras = await props.Thumbnail.OpenReadAsync();
                    using var ms = new MemoryStream();
                    using var ns = ras.AsStreamForRead();
                    await ns.CopyToAsync(ms); ms.Seek(0, SeekOrigin.Begin);
                    var bmp = new BitmapImage();
                    bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.DecodePixelWidth = 96; bmp.StreamSource = ms; bmp.EndInit(); bmp.Freeze();
                    artCache = bmp; artKey = key;
                }
                art = key == artKey ? artCache : null;
            }
            catch { }
            lastWasNull = false;
            Changed?.Invoke(new TrackInfo(title, artist, sess.SourceAppUserModelId, pos, dur, playing, art, DateTime.UtcNow));
        }
        catch { }
    }

    public async Task ToggleAsync() { try { var s = mgr?.GetCurrentSession(); if (s != null) await s.TryTogglePlayPauseAsync(); } catch { } }
    public async Task NextAsync() { try { var s = mgr?.GetCurrentSession(); if (s != null) await s.TrySkipNextAsync(); } catch { } }
    public async Task PrevAsync() { try { var s = mgr?.GetCurrentSession(); if (s != null) await s.TrySkipPreviousAsync(); } catch { } }

    public void Dispose()
    {
        poll?.Dispose();
        try
        {
            if (mgr != null)
            {
                mgr.SessionsChanged -= OnSessionsChanged;
                mgr.CurrentSessionChanged -= OnCurrentSessionChanged;
            }
            UnhookCurrent();
            current = null; mgr = null;
            artCache = null; artKey = "";
        }
        catch { }
    }

    public static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{(int)t.Minutes:00}:{(int)t.Seconds:00}" : $"{(int)t.Minutes}:{(int)t.Seconds:00}";
}
