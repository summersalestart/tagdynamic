using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using Screen = System.Windows.Forms.Screen;
using Bar = System.Windows.Shapes.Rectangle;
using Microsoft.Win32;

namespace DynIsland;

public partial class MainWindow
{
    private readonly DeviceAlerts alerts = new();
    private readonly AudioMonitor audio = new();
    private readonly DispatcherTimer volumeTimeout = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer frames = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromDays(1) };
    private MicrophoneMonitor? microphone;
    private readonly ScaleTransform[] bars = new ScaleTransform[8];
    private readonly SolidColorBrush accent = new();
    private CancellationTokenSource? updateRequest, lyricRequest;
    private TimedLyrics? lyrics;
    private string? lyricKey;
    private SettingsWindow? dashboard;
    private FileShelf? shelf;
    private bool closed;
    private static AppSettings Options => SettingsStore.Current;

    private void InitializeFeatures()
    {
        for (int i = 0; i < bars.Length; i++)
        {
            // Render transforms keep audio frames out of WPF measure/arrange.
            bars[i] = new ScaleTransform(1, 0.125);
            Equalizer.Children.Add(new Bar { Width = 3, Height = 16, RadiusX = 1.5, RadiusY = 1.5,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5), RenderTransform = bars[i],
                Margin = new Thickness(1, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center, Fill = accent });
        }
        frames.Tick += (_, _) =>
        {
            Span<float> levels = stackalloc float[8];
            audio.Bands.Read(levels);
            bool quiet = true;
            for (int i = 0; i < bars.Length; i++)
            {
                double next = Math.Max(0.125 + levels[i] * 0.875, bars[i].ScaleY * 0.78);
                if (next != bars[i].ScaleY) bars[i].ScaleY = next;
                if (next > 0.125) quiet = false;
            }
            // Back off while playback is silent or the endpoint is unavailable.
            int period = quiet ? 125 : 50;
            if (frames.Interval.TotalMilliseconds != period)
                frames.Interval = TimeSpan.FromMilliseconds(period);
        };
        MusicView.IsVisibleChanged += (_, _) =>
        {
            SyncAudio();
            if (!MusicView.IsVisible) StopProgress();
        };
        audio.VolumeChanged += ShowVolume;
        PillWrap.PreviewMouseWheel += (_, e) =>
        {
            if (!Options.WheelVolume || P_Scale.IsMouseOver || P_Opacity.IsMouseOver) return;
            audio.Adjust(0.02f * e.Delta / 120);
            e.Handled = true;
        };
        volumeTimeout.Tick += (_, _) => { volumeTimeout.Stop(); VolumeRow.Visibility = Visibility.Collapsed; };
        alerts.Changed += (title, detail) => DeviceNotice(title, detail);
        SystemEvents.PowerModeChanged += PowerChanged;
        updateTimer.Tick += async (_, _) => await CheckUpdatesAsync();
        PillWrap.AllowDrop = true;
        PillWrap.DragOver += FileShelf.ShelfDragOver;
        PillWrap.Drop += (_, e) =>
        {
            if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
            {
                OpenShelf();
                shelf!.AddFiles(files);
                FileShelf.ShelfDragOver(this, e);
            }
        };
    }

    private void ApplyFeatures()
    {
        popupHide.Interval = TimeSpan.FromSeconds(Math.Clamp(Options.PopupSeconds, 1, 60));
        PositionTopCenter();
        ApplyTheme();
        SyncAudio();
        SyncLyrics();
        bool enabled = Options.IslandEnabled;
        alerts.Bluetooth(enabled && Options.BluetoothAlerts);
        Dispatcher.InvokeAsync(() => { if (!closed) alerts.CheckPower(Options.IslandEnabled && Options.BatteryAlerts); });
        if (!enabled || !Options.MicIndicator)
        {
            microphone?.Dispose();
            microphone = null;
            MicBadge.Visibility = Visibility.Collapsed;
        }
        else if (microphone == null)
        {
            MicrophoneMonitor? source = null;
            source = new MicrophoneMonitor(active => Dispatcher.InvokeAsync(() =>
            {
                if (closed || microphone != source) return;
                MicBadge.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                if (active) ShowPopup();
            }));
            microphone = source;
        }
        if (!Options.CheckUpdates)
        {
            updateTimer.Stop();
            updateRequest?.Cancel();
        }
        else if (!updateTimer.IsEnabled)
        {
            updateTimer.Start();
            _ = CheckUpdatesAsync();
        }
    }

    private void SyncAudio()
    {
        if (closed) return;
        bool active = Options.IslandEnabled && Options.Visualizer && MusicView.IsVisible && track?.Playing == true;
        audio.Configure(Options.IslandEnabled && (Options.VolumeHud || Options.WheelVolume || active), active);
        Equalizer.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        frames.IsEnabled = active;
    }

    private void ShowVolume(float level, bool muted)
    {
        if (closed || !Options.VolumeHud || !CanShow()) return;
        VolumeLabel.Text = muted ? "Muted" : "Volume";
        VolumePercent.Text = $"{level:P0}";
        VolumeLevel.Foreground = muted ? System.Windows.Media.Brushes.Gray : accent;
        VolumeLevel.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty,
            new DoubleAnimation(level * 100, ScaledMs(140)) { EasingFunction = new QuadraticEase() });
        VolumeRow.Visibility = Visibility.Visible;
        ShowPopup();
        RestartHideClock();
        volumeTimeout.Stop();
        volumeTimeout.Start();
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs e) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (closed) return;
            if (e.Mode == PowerModes.Resume) UpdateClock();
            alerts.CheckPower(Options.IslandEnabled && Options.BatteryAlerts);
        });

    private void DeviceNotice(string title, string text)
    {
        if (closed || !CanShow() || current == State.Settings) return;
        OnNotif(new IslandNotification("DynIsland", title, text, DateTime.Now), force: true);
        RestartHideClock();
        if (title == "Power connected") NotifLetter.Text = "⚡";
        else if (title == "Low battery") NotifLetter.Text = "!";
        if (title == "Power connected" && !FastAnims)
            NotifLetter.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, ScaledMs(420))
                { AutoReverse = true, RepeatBehavior = new RepeatBehavior(3), FillBehavior = FillBehavior.Stop });
    }

    private async Task CheckUpdatesAsync()
    {
        updateRequest?.Cancel();
        using var request = new CancellationTokenSource();
        updateRequest = request;
        try
        {
            var result = await OnlineServices.CheckAsync(request.Token);
            if (!request.IsCancellationRequested && result.newer)
                DeviceNotice(result.message, "Open Settings to view the release on GitHub.");
        }
        catch (OperationCanceledException) { }
        finally { if (updateRequest == request) updateRequest = null; }
    }

    private void SyncLyrics()
    {
        string? key = Options.IslandEnabled && Options.Lyrics && track != null ? trackKey : null;
        if (lyricKey == key) return;
        lyricKey = key;
        lyricRequest?.Cancel();
        lyrics = null;
        progressTick.Stop();
        LyricLine.Visibility = Visibility.Collapsed;
        if (key != null && track != null) _ = LoadLyricsAsync(track);
    }

    private async Task LoadLyricsAsync(TrackInfo song)
    {
        using var request = new CancellationTokenSource();
        lyricRequest = request;
        try
        {
            var found = await OnlineServices.LyricsAsync(song.Artist, song.Title, song.Duration, request.Token);
            if (request.IsCancellationRequested || found == null) return;
            lyrics = found;
            LyricLine.Visibility = Visibility.Visible;
            LyricLine.Text = found.At(shown);
            if (MusicView.IsVisible) { UpdateProgressText(); MorphToContent(); }
        }
        catch (Exception ex) { Dbg.Log(ex.GetType().Name); }
        finally { if (lyricRequest == request) lyricRequest = null; }
    }

    private void ApplyTheme()
    {
        var system = SystemParameters.WindowGlassColor;
        var green = Color.FromRgb(30, 215, 96);
        var color = Options.Theme == "Accent" ? system : green;
        if (Options.AlbumColors && track?.Art is { } cover)
        {
            var small = new TransformedBitmap(cover, new ScaleTransform(8d / cover.PixelWidth, 8d / cover.PixelHeight));
            var bitmap = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            int best = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte r = pixels[i+2], g = pixels[i+1], b = pixels[i];
                int bright = Math.Max(r, Math.Max(g, b));
                int score = (bright - Math.Min(r, Math.Min(g, b))) * bright;
                if (score <= best || pixels[i+3] < 128) continue;
                best = score;
                color = Color.FromRgb(r, g, b);
            }
        }
        if (color.R + color.G + color.B < 310)
            color = Color.FromRgb((byte)(80 + color.R * 0.68), (byte)(80 + color.G * 0.68), (byte)(80 + color.B * 0.68));
        accent.Color = color;
        Progress.Background = SrcText.Foreground = accent;
        PillGlow.BorderBrush = accent;
        PillGlow.Effect = !FastAnims && Options.AlbumColors && track?.Art != null && Options.Theme != "Minimal"
            ? new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 9, Color = color, ShadowDepth = 0, Opacity = 0.8 }
            : null;
        Pill.Background = Options.Theme switch
        {
            "Glass" => new LinearGradientBrush(Color.FromArgb(224, 58, 62, 77), Color.FromArgb(188, 16, 18, 27), 80),
            "Minimal" => new SolidColorBrush(Color.FromRgb(27, 27, 30)),
            "Accent" => new SolidColorBrush(Color.FromRgb((byte)(system.R / 5), (byte)(system.G / 5), (byte)(system.B / 5))),
            _ => System.Windows.Media.Brushes.Black
        };
        Pill.BorderBrush = Options.Theme == "Minimal" ? System.Windows.Media.Brushes.Transparent :
            new SolidColorBrush(Color.FromArgb(Options.AlbumColors && track?.Art != null ? (byte)145 : (byte)55, color.R, color.G, color.B));
        Pill.CornerRadius = PillGlow.CornerRadius = new CornerRadius(Options.Theme == "Minimal" ? 10 : Options.CornerRadius);
        ArtBackdrop.Source = track?.Art;
        ArtBackdrop.Visibility = !FastAnims && Options.Theme != "Minimal" && track?.Art != null
            ? Visibility.Visible : Visibility.Collapsed;
    }

    public void OpenDashboard()
    {
        if (dashboard != null) { dashboard.Activate(); return; }
        dashboard = new SettingsWindow(this);
        dashboard.Closed += (_, _) => dashboard = null;
        dashboard.Show();
        dashboard.Activate();
    }

    public void OpenShelf()
    {
        if (shelf == null)
        {
            shelf = new FileShelf();
            shelf.Closing += (_, e) =>
            {
                if (closed || Dispatcher.HasShutdownStarted) return;
                e.Cancel = true;
                shelf.Hide();
            };
        }
        shelf.Show();
        shelf.Activate();
    }

    private void Dashboard_Click(object sender, RoutedEventArgs e) => OpenDashboard();
    private void Shelf_Click(object sender, RoutedEventArgs e) => OpenShelf();

    private void DisposeFeatures()
    {
        closed = true;
        SystemEvents.PowerModeChanged -= PowerChanged;
        SystemEvents.DisplaySettingsChanged -= DisplaysChanged;
        SystemEvents.TimeChanged -= TimeChanged;
        updateTimer.Stop();
        frames.Stop();
        microphone?.Dispose();
        volumeTimeout.Stop();
        updateRequest?.Cancel();
        lyricRequest?.Cancel();
        audio.Dispose();
        alerts.Dispose();
    }

    private void DisplaysChanged(object? sender, EventArgs e) => PositionTopCenter();
    private static Screen? TargetScreen() =>
        Screen.AllScreens.FirstOrDefault(s => s.DeviceName == Options.Monitor) ?? Screen.PrimaryScreen;

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Bounds bounds);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassNameW(IntPtr window, [Out] char[] name, int count);
    private bool CanShow()
    {
        if (!Options.IslandEnabled) return false;
        if (!Options.HideFullscreen) return true;
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || window == GetShellWindow() || !GetWindowRect(window, out var rect)) return true;
        var screen = TargetScreen();
        if (screen == null) return true;
        var bounds = screen.Bounds;
        if (rect.Left > bounds.Left || rect.Top > bounds.Top || rect.Right < bounds.Right || rect.Bottom < bounds.Bottom) return true;
        var name = new char[128];
        return new string(name, 0, GetClassNameW(window, name, name.Length)) is "Progman" or "WorkerW";
    }
}
