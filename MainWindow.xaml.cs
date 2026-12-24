using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Windows.Input;
using Microsoft.Win32;

namespace tag;

public partial class MainWindow : Window
{
    private enum State { Idle, Music, Notification, Settings, Prompt }
    private State current = State.Idle;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer progressTick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer notifTimer = new();
    private readonly DispatcherTimer musicTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    // Hover intent: swallows edge jitter so rapid in/out can't spam transitions.
    private readonly DispatcherTimer hoverIn = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly DispatcherTimer hoverOut = new() { Interval = TimeSpan.FromMilliseconds(220) };
    // Popup mode: the island stays hidden until something wakes it (hotkey,
    // new music, preview). It then stays for 5 s and hides, whatever card is
    // showing (settings, music, notification). Hovering holds it open; when
    // the pointer leaves, a fresh 5 s of no hover starts.
    private const double PopupShowSeconds = 5;
    private readonly DispatcherTimer popupHide = new() { Interval = TimeSpan.FromSeconds(PopupShowSeconds) };
    private bool popupShown;   // transient session flag (popup mode only)
    private readonly WeatherService weather = new();
    private readonly MediaService media = new();
    private readonly NotificationService notifs = new();
    private readonly CancellationTokenSource cts = new();

    // --- smooth timeline state: extrapolate monotonically from the last
    // server sample; only snap on track change / real seek / pause.
    private TrackInfo? track;
    private string trackKey = "";
    private DateTime musicEndedAt = DateTime.MinValue; // when the last session ended
    private TimeSpan shown = TimeSpan.Zero;   // displayed position (monotonic)
    private TimeSpan dur = TimeSpan.Zero;     // track length (kept separately: Spotify may report 0 briefly)
    private DateTime lastTick = DateTime.UtcNow;
    private int behindCount;                  // consecutive stale-behind samples (seek confirmation)
    private TimeSpan lastSrvPos;              // last server position sample (dead-timeline detection)
    private int srvStall;                     // consecutive samples where the server position didn't move
    private DateTime lastTrackLog = DateTime.MinValue; // rate limit for the media heartbeat
    private DateTime forceSnapUntil = DateTime.MinValue; // user pressed a transport button: trust server
    private bool? lastPlaying;                // last rendered play/pause icon state
    private bool hovered;
    private readonly ScaleTransform islandScale = new(1, 1);
    private bool sliderDirty;
    private static readonly System.Windows.Media.Brush WeatherWarm = FrozenBrush(0xFFD76A);
    private static readonly System.Windows.Media.Brush WeatherCool = FrozenBrush(0xC9C9D1);

    private static System.Windows.Media.Brush FrozenBrush(uint rgb)
    {
        var b = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        b.Freeze();
        return b;
    }

    public MainWindow()
    {
        InitializeComponent();
        PillWrap.LayoutTransform = islandScale;
        ApplySettings();
        syncUi = false;
        // Popup mode starts invisible: nothing to render until the hotkey pops it up.
        if (!WantVisible) { BeginAnimation(OpacityProperty, null); Opacity = 0; }
        PositionTopCenter();
        SystemEvents.DisplaySettingsChanged += (_, _) => PositionTopCenter();

        clock.Tick += (_, _) => UpdateClock();
        UpdateClock();
        clock.Start();

        progressTick.Tick += (_, _) => UpdateProgress();
        // progressTick runs only while a song is playing.
        // Sliders preview live in ValueChanged and save once on mouse release.
        foreach (var sl in new System.Windows.Controls.Slider[] { P_Scale, P_Opacity })
            sl.PreviewMouseLeftButtonUp += (_, _) => SaveSliderSettings();

        notifTimer.Tick += (_, _) => { notifTimer.Stop(); if (!promptActive) ShowForTrackOrIdle(); };
        musicTimer.Tick += (_, _) =>
        {
            musicTimer.Stop();
            // Settle back to the compact song pill while music keeps playing.
            if (!hovered && current == State.Music && track?.Playing == true)
                Show(State.Idle);
        };

        Loaded += async (_, _) =>
        {
            MakeOverlay();
            // Popup mode: invisible from the very first frame (no flash at startup).
            if (!WantVisible) { BeginAnimation(OpacityProperty, null); Opacity = 0; Visibility = Visibility.Hidden; }
            PositionTopCenter();
            _ = weather.StartAsync(cts.Token);
            weather.Updated += w => Dispatcher.BeginInvoke(() => UpdateWeather(w));
            _ = weather.RefreshAsync().ContinueWith(_ => { var l = weather.Last; if (l != null) Dispatcher.BeginInvoke(() => UpdateWeather(l)); });
            notifs.Arrived += n => OnNotif(n);
            _ = notifs.StartAsync();
            media.Changed += OnTrack;
            await media.StartAsync();
            ResumeTimer();
            Dbg.Log($"render tier={RenderCapability.Tier >> 16} fastAnims={FastAnims}");
            if (WantVisible) AnimateIn();
        };
        popupHide.Tick += (_, _) => { popupHide.Stop(); Dbg.Log("popup auto-hide"); HidePopup(); };
        PromptServer.Arrived += ShowPrompt;
        PromptServer.Finished += OnPromptFinished;
        MouseEnter += (_, _) => { hoverOut.Stop(); hoverIn.Stop(); hoverIn.Start(); };
        MouseLeave += (_, _) => { hoverIn.Stop(); hoverOut.Stop(); hoverOut.Start(); };
        hoverIn.Tick += (_, _) => { hoverIn.Stop(); Dbg.Log("hover in"); HoverExpand(true); };
        hoverOut.Tick += (_, _) => { hoverOut.Stop(); Dbg.Log("hover out"); HoverExpand(false); };
        idleDefer.Tick += (_, _) => { idleDefer.Stop(); DoShow(State.Idle); };
    }

    public void ApplySettings()
    {
        var s = SettingsStore.Current;
        // Disabling the island drops any live session - and any pending CLI
        // prompt, since there would be nowhere to show it.
        if (!s.IslandEnabled)
        {
            popupShown = false; popupHide.Stop();
            if (promptActive) PromptServer.CancelAll("unavailable");
        }
        UpdateVisibility();
        ApplyAppearance();
        Pill.CornerRadius = PillGlow.CornerRadius = new CornerRadius(s.CornerRadius);
        notifTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(s.NotificationSeconds, 2, 30));
        var btnVis = s.ShowControls ? Visibility.Visible : Visibility.Collapsed;
        PrevBtn.Visibility = PlayBtn.Visibility = NextBtn.Visibility = btnVis;
        ArtImage.Source = track?.Art;
        _ = media.StartAsync();
        if (s.NotificationsEnabled) _ = notifs.StartAsync();
        ReloadHotkey();
        RefreshIdleMode();
        UpdateClock();
        if (weather.Last != null) UpdateWeather(weather.Last);
        SyncSettingsUi();
    }

    // ---- quick settings inside the pill ----
    private bool syncUi = true;

    /// <summary>Copies the saved settings into the quick settings controls
    /// without firing their change handlers.</summary>
    private void SyncSettingsUi()
    {
        bool prev = syncUi; syncUi = true;
        var s = SettingsStore.Current;
        P_Time.IsChecked = s.ShowTime;
        P_Hour24.IsChecked = s.Use24Hour;
        P_Sec.IsChecked = s.ShowSeconds;
        P_Weather.IsChecked = s.ShowWeather;
        P_F.IsChecked = s.UseFahrenheit;
        P_Controls.IsChecked = s.ShowControls;
        P_Notif.IsChecked = s.NotificationsEnabled;
        P_Scale.Value = s.IslandScale;
        P_Opacity.Value = s.IslandOpacity;
        sliderDirty = false;
        syncUi = prev;
    }

    /// <summary>Live appearance preview (size/opacity). Changes no other
    /// settings and does no service work, so dragging stays light.</summary>
    private void ApplyAppearance()
    {
        var s = SettingsStore.Current;
        PillWrap.Opacity = s.IslandOpacity;
        // Keep the scaled pill inside the window: the island scale drops below
        // the user's value only when the logical screen is narrower than the
        // quick settings view.
        double winW = double.IsNaN(Width) ? MaxWindowWidth : Width;
        double scale = Math.Min(s.IslandScale, winW / MinPillWidth);
        islandScale.ScaleX = islandScale.ScaleY = scale;
        PillWrap.MaxWidth = winW / scale;
        ScaleValue.Text = $"{Math.Round(s.IslandScale * 100)}%";
        OpacityValue.Text = $"{Math.Round(s.IslandOpacity * 100)}%";
    }

    private void SettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (syncUi) return;
        var s = SettingsStore.Current;
        s.ShowTime = P_Time.IsChecked == true;
        s.Use24Hour = P_Hour24.IsChecked == true;
        s.ShowSeconds = P_Sec.IsChecked == true;
        s.ShowWeather = P_Weather.IsChecked == true;
        s.UseFahrenheit = P_F.IsChecked == true;
        s.ShowControls = P_Controls.IsChecked == true;
        s.NotificationsEnabled = P_Notif.IsChecked == true;
        SettingsStore.Save();
        ApplySettings();
    }

    private void SettingsSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (syncUi) return;
        var s = SettingsStore.Current;
        s.IslandScale = P_Scale.Value;
        s.IslandOpacity = P_Opacity.Value;
        sliderDirty = true;
        ApplyAppearance(); // live preview only
    }

    /// <summary>Saves the slider settings once, when the drag or click ends.</summary>
    private void SaveSliderSettings()
    {
        if (!sliderDirty) return;
        sliderDirty = false;
        SettingsStore.Save();
    }

    private void Gear_Click(object sender, RoutedEventArgs e)
    {
        Show(State.Settings);
    }

    /// <summary>Master visibility: the island shows only when enabled and a
    /// popup session is running.</summary>
    private bool WantVisible => SettingsStore.Current.IslandEnabled && popupShown;

    /// <summary>Fades the whole island in/out instead of popping visibility.
    /// A show that lands mid fade-out reverses from the current opacity, so
    /// the pill never snaps.</summary>
    private void UpdateVisibility()
    {
        if (WantVisible)
        {
            if (Visibility == Visibility.Visible && Opacity >= 0.999) return;
            // Start from the current opacity, so a show that lands mid
            // fade-out reverses instead of snapping.
            double from = Visibility == Visibility.Visible ? Opacity : 0;
            Visibility = Visibility.Visible;
            BeginAnimation(OpacityProperty, null);
            Opacity = from;
            BeginAnimation(OpacityProperty, new DoubleAnimation(from, 1, ScaledMs(250))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        else if (Visibility == Visibility.Visible)
        {
            Dbg.Log($"hide fade start opacity={Opacity:F2}");
            var f = new DoubleAnimation(Opacity, 0, ScaledMs(180))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            f.Completed += (_, _) =>
            {
                Dbg.Log($"hide fade completed: wantVisible={WantVisible} opacity={Opacity:F2} vis={Visibility}");
                if (WantVisible) return;
                Visibility = Visibility.Hidden;
                ResetToCompact();
            };
            BeginAnimation(OpacityProperty, f);
        }
    }

    // ---- hotkey popup session ----
    private void ShowPopup()
    {
        // Only a new session starts the clock. A music or notification event
        // during a visible session must not extend the 5 s.
        if (!SettingsStore.Current.IslandEnabled || popupShown) return;
        popupShown = true;
        Dbg.Log("ShowPopup: session started");
        RestartHideClock();
        UpdateVisibility();
        // A prompt that was on screen when the island was hidden comes back
        // with the island: the caller is still blocked waiting for an answer.
        if (promptActive && activePrompt != null) Show(State.Prompt);
        if (track?.Playing == true && !progressTick.IsEnabled)
        {
            // Only anchor the clock when it actually had stopped, so a show
            // during playback never eats the time already extrapolated.
            lastTick = DateTime.UtcNow;
            progressTick.Start();
        }
    }

    /// <summary>Starts a fresh, full 5 s countdown unless the pointer is on
    /// the island. The countdown ignores which view is showing: settings,
    /// music and notification cards do not pause or extend it.</summary>
    private void RestartHideClock()
    {
        popupHide.Stop();
        // A pending CLI answer must never be eaten by the auto-hide clock.
        if (promptActive) return;
        if (popupShown && !hovered) popupHide.Start();
    }

    private void HidePopup()
    {
        popupShown = false;
        popupHide.Stop();
        hoverIn.Stop(); hoverOut.Stop();
        musicTimer.Stop(); notifTimer.Stop(); idleDefer.Stop();
        if (hovered) { hovered = false; AnimateHoverChrome(false); }
        UpdateVisibility();
        if (Visibility != Visibility.Visible) ResetToCompact();
    }

    /// <summary>Snaps every view back to the compact pill while the window is
    /// invisible, so the next popup opens from the pill, not the last card.</summary>
    private void ResetToCompact()
    {
        idleDefer.Stop();
        // progressTick deliberately keeps running: hiding the island must not
        // freeze the song position (UpdateProgress stops it when playback ends).
        animGen++; morphGen++;
        current = State.Idle;
        foreach (var v in Views())
        {
            v.Visibility = v == IdleView ? Visibility.Visible : Visibility.Collapsed;
            ResetView(v);
        }
        HoverDip.BeginAnimation(TranslateTransform.YProperty, null);
        HoverDip.Y = 0;
        PillWrap.BeginAnimation(WidthProperty, null);
        PillWrap.BeginAnimation(HeightProperty, null);
        PillWrap.Width = double.NaN; PillWrap.Height = double.NaN;
        UpdateProgressText();
        UpdateLayout();
    }

    private FrameworkElement[] Views() => new FrameworkElement[] { IdleView, MusicView, SettingsView, NotifView, PromptView };

    /// <summary>Removes animations and restores a view's resting fade and shift.</summary>
    private void ResetView(FrameworkElement v)
    {
        v.BeginAnimation(OpacityProperty, null);
        v.Opacity = 1;
        var sh = ShiftOf(v);
        if (sh == null) return;
        sh.BeginAnimation(TranslateTransform.YProperty, null);
        sh.Y = 0;
    }

    // ---- window overlay ----
    private void MakeOverlay()
    {
        var h = new WindowInteropHelper(this).Handle;
        int ex = GetWindowLong(h, GWL_EXSTYLE);
        SetWindowLong(h, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
    }

    private double DpiX => PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;

    private const double TopOffset = 24; // gap between screen top and window top
    // Largest fixed window: widest pill (music at 140%) and tallest pill
    // (settings at 140%) plus outer padding. CenterNow shrinks it to the
    // logical screen when the screen is smaller (high display scaling).
    private const double MaxWindowWidth = 768, MaxWindowHeight = 544;
    private const double MinPillWidth = 446; // unscaled width of the quick settings view

    /// <summary>Software rendering (tier 0/1: RDP, old GPUs, power-saver)
    /// makes layered-window resizes choppy regardless of easing — there we
    /// use short fades instead of full morphs.</summary>
    private static bool FastAnims => (RenderCapability.Tier >> 16) < 2;
    private TimeSpan ScaledMs(double baseMs)
    {
        double ms = FastAnims ? Math.Min(baseMs, 160) : baseMs;
        return TimeSpan.FromMilliseconds(ms / Math.Max(0.4, SettingsStore.Current.AnimationSpeed));
    }

    private void CenterNow()
    {
        try
        {
            var screen = System.Windows.Forms.Screen.PrimaryScreen;
            if (screen == null) return;
            double dpi = DpiX;
            var wa = screen.WorkingArea;
            double waW = wa.Width / dpi, waH = wa.Height / dpi;
            // Clamp the window to the logical screen so the pill cannot go
            // off-screen on a small screen or at high display scaling.
            double winW = Math.Min(MaxWindowWidth, waW);
            double winH = Math.Min(MaxWindowHeight, waH);
            Width = winW;
            Height = winH;
            Left = wa.Left / dpi + (waW - winW) / 2;
            Top = wa.Top / dpi + Math.Min(TopOffset, waH - winH);
            ApplyAppearance(); // refits the island scale and pill width to winW
        }
        catch { }
    }

    private void PositionTopCenter()
    {
        try { Dispatcher.BeginInvoke(CenterNow, DispatcherPriority.Loaded); }
        catch { }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var src = (HwndSource)PresentationSource.FromVisual(this);
            src?.AddHook(WndProc);
            // Global island toggle, combo stored in settings. Works from any app.
            ReloadHotkey();
        }
        catch (Exception ex) { Dbg.Log("hotkey register failed: " + ex.Message); }
        PositionTopCenter();
    }

    private uint regMods, regVk; // currently registered combo (avoids re-register churn)
    public bool HotkeyActive { get; private set; }

    /// <summary>(Re)registers the global toggle hotkey from settings.
    /// Skips when unchanged; reports conflicts via <see cref="HotkeyActive"/>.</summary>
    public void ReloadHotkey()
    {
        try
        {
            var h = new WindowInteropHelper(this).Handle;
            if (h == IntPtr.Zero) return;
            var s = SettingsStore.Current;
            if (s.HotkeyMods == regMods && s.HotkeyVk == regVk && HotkeyActive) return;
            try { UnregisterHotKey(h, HOTKEY_ID); } catch { }
            HotkeyActive = false;
            regMods = 0; regVk = 0;
            if (s.HotkeyMods != 0 && s.HotkeyVk != 0)
            {
                if (RegisterHotKey(h, HOTKEY_ID, s.HotkeyMods, s.HotkeyVk))
                { regMods = s.HotkeyMods; regVk = s.HotkeyVk; HotkeyActive = true; }
                else Dbg.Log($"hotkey {HotkeyText(s.HotkeyMods, s.HotkeyVk)} register failed (in use?)");
            }
        }
        catch (Exception ex) { Dbg.Log("hotkey reload failed: " + ex.Message); }
    }

    /// <summary>"Ctrl+Shift+D" style text for a mods+vk combo.</summary>
    public static string HotkeyText(uint mods, uint vk)
    {
        var parts = new List<string>();
        if ((mods & MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((mods & MOD_SHIFT) != 0) parts.Add("Shift");
        if ((mods & MOD_ALT) != 0) parts.Add("Alt");
        if ((mods & MOD_WIN) != 0) parts.Add("Win");
        parts.Add(KeyName(vk));
        return string.Join("+", parts);
    }

    private static string KeyName(uint vk)
    {
        if ((vk >= 'A' && vk <= 'Z') || (vk >= '0' && vk <= '9')) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1);
        return $"VK{vk:X2}";
    }

    /// <summary>Parses "Ctrl+Shift+D" / "Alt+F4" style text. Requires at
    /// least one modifier and a letter, digit, or F-key.</summary>
    public static bool TryParseHotkey(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        var tokens = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return false;
        foreach (var t in tokens[..^1])
        {
            if (t.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || t.Equals("Control", StringComparison.OrdinalIgnoreCase)) mods |= MOD_CONTROL;
            else if (t.Equals("Shift", StringComparison.OrdinalIgnoreCase)) mods |= MOD_SHIFT;
            else if (t.Equals("Alt", StringComparison.OrdinalIgnoreCase)) mods |= MOD_ALT;
            else if (t.Equals("Win", StringComparison.OrdinalIgnoreCase) || t.Equals("Windows", StringComparison.OrdinalIgnoreCase)) mods |= MOD_WIN;
            else return false;
        }
        string k = tokens[^1].ToUpperInvariant();
        if (k.Length == 1 && ((k[0] >= 'A' && k[0] <= 'Z') || (k[0] >= '0' && k[0] <= '9'))) vk = k[0];
        else if (k.Length >= 2 && k[0] == 'F' && int.TryParse(k[1..], out int f) && f >= 1 && f <= 24) vk = (uint)(0x70 + f - 1);
        else return false;
        return mods != 0 && vk != 0;
    }

    private DateTime lastHotkey = DateTime.MinValue;
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            handled = true;
            // Key auto-repeat would flutter the toggle: debounce 400 ms.
            if ((DateTime.UtcNow - lastHotkey).TotalMilliseconds < 400) return IntPtr.Zero;
            lastHotkey = DateTime.UtcNow;
            Dispatcher.BeginInvoke(ToggleIsland);
        }
        return IntPtr.Zero;
    }

    /// <summary>Tray + hotkey entry point: shows or hides the popup session.</summary>
    public void ToggleIsland()
    {
        if (popupShown) { Dbg.Log("hotkey hid popup"); HidePopup(); }
        else { Dbg.Log("hotkey showed popup"); ShowPopup(); }
    }

    // ---- clock / weather ----
    private void UpdateClock()
    {
        var s = SettingsStore.Current;
        var now = DateTime.Now;
        string fmt = s.Use24Hour ? (s.ShowSeconds ? "HH:mm:ss" : "HH:mm") : (s.ShowSeconds ? "h:mm:ss tt" : "h:mm tt");
        ClockText.Text = s.ShowTime ? now.ToString(fmt) : now.ToString("ddd d MMM");
        UpdateTimer();
    }

    private void UpdateWeather(WeatherInfo w)
    {
        string key = WeatherIconKey(w.Condition);
        WeatherIcon.Data = (Geometry)FindResource(key);
        WeatherIcon.Stroke = key is "LucideSun" or "LucideCloudLightning" ? WeatherWarm : WeatherCool;
        WeatherText.Text = WeatherService.FormatTemp(w.TempC);
        WeatherCond.Text = string.IsNullOrEmpty(w.Place) ? w.Condition : $"{w.Condition} · {w.Place}";
    }

    private static string WeatherIconKey(string cond)
    {
        if (cond.Contains("Thunder") || cond.Contains("Storm")) return "LucideCloudLightning";
        if (cond.Contains("Snow")) return "LucideCloudSnow";
        if (cond.Contains("Drizzle") || cond.Contains("Rain") || cond.Contains("Showers")) return "LucideCloudRain";
        if (cond.Contains("Fog")) return "LucideCloudFog";
        if (cond == "Clear" || cond == "Mostly Clear") return "LucideSun";
        return "LucideCloud";
    }

    /// <summary>Idle pill shows weather, or the compact song pill while music plays.</summary>
    private void RefreshIdleMode()
    {
        bool playing = track?.Playing == true;
        bool showWx = SettingsStore.Current.ShowWeather && !playing;
        MiniMusic.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        WeatherGroup.Visibility = showWx ? Visibility.Visible : Visibility.Collapsed;
        MusicDot.Visibility = track != null && !playing ? Visibility.Visible : Visibility.Collapsed;
        if (playing && track != null)
        {
            MiniTitle.Text = string.IsNullOrWhiteSpace(track.Title) ? "Unknown title" : track.Title;
            UpdateMiniLeft();
        }
    }

    private void UpdateMiniLeft()
    {
        if (track == null) return;
        var left = dur - shown;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        MiniLeft.Text = "−" + MediaService.Fmt(left);
    }

    // ---- countdown timer (native island timer: Windows exposes no API
    // for the Clock app's timers, so the island runs its own) ----
    private DateTime? timerEndsAt;
    private TimeSpan timerTotal;

    public bool IsTimerRunning => timerEndsAt.HasValue && timerEndsAt.Value > DateTime.UtcNow;
    public TimeSpan TimerRemaining => IsTimerRunning ? timerEndsAt!.Value - DateTime.UtcNow : TimeSpan.Zero;

    public void StartTimer(TimeSpan d)
    {
        if (d <= TimeSpan.Zero || d.TotalHours > 24) return;
        timerTotal = d;
        timerEndsAt = DateTime.UtcNow + d;
        SettingsStore.Current.TimerMinutes = d.TotalMinutes;
        SettingsStore.Current.TimerEndsAtUtc = timerEndsAt;
        SettingsStore.Save();
        UpdateTimer();
        MorphToContent();
    }

    public void CancelTimer()
    {
        timerEndsAt = null;
        SettingsStore.Current.TimerEndsAtUtc = null;
        SettingsStore.Save();
        UpdateTimer();
        MorphToContent();
    }

    private void ResumeTimer()
    {
        var ends = SettingsStore.Current.TimerEndsAtUtc;
        if (ends.HasValue && ends.Value > DateTime.UtcNow)
        {
            timerEndsAt = ends.Value;
            timerTotal = TimeSpan.FromMinutes(Math.Clamp(SettingsStore.Current.TimerMinutes, 1, 1440));
            UpdateTimer();
        }
        else if (ends.HasValue)
        {
            SettingsStore.Current.TimerEndsAtUtc = null;
            SettingsStore.Save();
        }
    }

    private void UpdateTimer()
    {
        if (IsTimerRunning)
        {
            TimerGroup.Visibility = Visibility.Visible;
            TimerText.Text = MediaService.Fmt(TimerRemaining);
        }
        else
        {
            if (timerEndsAt.HasValue) FinishTimer(); // reached zero since last tick
            TimerGroup.Visibility = Visibility.Collapsed;
        }
    }

    private void FinishTimer()
    {
        timerEndsAt = null;
        SettingsStore.Current.TimerEndsAtUtc = null;
        SettingsStore.Save();
        _ = Task.Run(() =>
        {
            try { for (int i = 0; i < 3; i++) { Console.Beep(880, 320); Thread.Sleep(180); } } catch { }
        });
        OnNotif(new IslandNotification("Timer", "Time's up",
            $"Your {MediaService.Fmt(timerTotal)} timer finished.", DateTime.Now));
    }

    // ---- media ----
    private void OnTrack(TrackInfo? t)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (t == null && track == null) return; // nothing changed
            bool wasPlaying = track?.Playing == true;
            track = t;
            if (t != null)
            {
                // Identity excludes duration: Spotify can report it as 0 briefly
                // or revise it, which must never look like a track change.
                string key = $"{t.Title}\0{t.Artist}\0{t.AppId}";
                bool isNew = key != trackKey;
                trackKey = key;
                if (t.Duration > TimeSpan.Zero) dur = t.Duration;

                // Dead-timeline guard: some sources (Chrome above all) report
                // Position=0 for the whole song while Duration is correct.
                // Believing those samples would drag our extrapolated position
                // back to 0 every few seconds, so a backward snap is only
                // trusted once the server position has actually moved.
                bool liveBefore = srvStall < 2;
                double srvDelta = (t.Position - lastSrvPos).TotalSeconds;
                if (isNew || srvDelta > 0.4) srvStall = 0;
                else srvStall++;
                lastSrvPos = t.Position;
                bool srvLive = srvStall < 2;

                double shownBefore = shown.TotalSeconds;
                bool snapped = false;
                if (isNew || !t.Playing)
                {
                    // New song: always trust the server. Pause: trust it too,
                    // unless its timeline is dead (a paused Chrome tab says 0).
                    if (isNew || srvLive) { shown = ClampPos(t.Position, dur); snapped = true; }
                    behindCount = 0;
                }
                else
                {
                    // Same song still playing: our local clock is smoother than the
                    // server's cadence. Forward jumps = real seek forward, snap at
                    // once. Backward jumps are usually stale samples, so demand
                    // confirmation (or a recent button press) before snapping.
                    double diff = (t.Position - shown).TotalSeconds;
                    if (diff > 2.5) { shown = ClampPos(t.Position, dur); behindCount = 0; snapped = true; }
                    else if (diff < -2.5 && srvLive)
                    {
                        behindCount++;
                        if (DateTime.UtcNow < forceSnapUntil || behindCount >= 2)
                        { shown = ClampPos(t.Position, dur); behindCount = 0; snapped = true; }
                    }
                    else behindCount = 0;
                }
                lastTick = DateTime.UtcNow;
                if (isNew || snapped || liveBefore != srvLive ||
                    (DateTime.UtcNow - lastTrackLog).TotalSeconds > 12)
                {
                    lastTrackLog = DateTime.UtcNow;
                    Dbg.Log($"track app={FriendlyApp(t.AppId)} new={isNew} play={t.Playing} " +
                            $"srv={t.Position.TotalSeconds:F1}s dur={dur.TotalSeconds:F1}s " +
                            $"shown={shown.TotalSeconds:F1}s live={srvLive} behind={behindCount}");
                }
                if (!isNew && shown.TotalSeconds < shownBefore - 0.5)
                    Dbg.Log($"timeline snapped back: {shownBefore:F1}s -> {shown.TotalSeconds:F1}s " +
                            $"(server said {t.Position.TotalSeconds:F1}s, live={srvLive})");

                if (isNew)
                {
                    SongTitle.Text = string.IsNullOrWhiteSpace(t.Title) ? "Unknown title" : t.Title;
                    SongArtist.Text = string.IsNullOrWhiteSpace(t.Artist) ? FriendlyApp(t.AppId) : t.Artist;
                    SrcText.Text = FriendlyApp(t.AppId);
                    if (t.Art != null)
                    {
                        // Crossfade the artwork instead of swapping it instantly.
                        ArtImage.Source = t.Art;
                        ArtImage.BeginAnimation(OpacityProperty, null);
                        ArtImage.Opacity = 0;
                        ArtImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, ScaledMs(300))
                        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                    }
                    else ArtImage.Source = t.Art;
                }
                if (lastPlaying != t.Playing) { SetPlayIcon(t.Playing); lastPlaying = t.Playing; }
                // Keep extrapolating while the island is hidden too: the position
                // must be current the moment it pops up again, and the source's
                // own timeline may be dead (Chrome reports 0).
                if (t.Playing) { if (!progressTick.IsEnabled) progressTick.Start(); }
                else progressTick.Stop();

                RefreshIdleMode();
                UpdateProgressText();

                // A player that just closed can send one last playing sample.
                // Do not treat that echo as a new play or a resume.
                bool echo = !isNew && (DateTime.UtcNow - musicEndedAt).TotalSeconds < 3;
                if (current != State.Notification && current != State.Settings && t.Playing && !echo && (!wasPlaying || isNew))
                {
                    // Expand for the new event, then settle back to the compact pill.
                    Show(State.Music);
                    musicTimer.Stop(); musicTimer.Start();
                    // New music wakes the island even if it was hidden.
                    Dbg.Log($"media event: new={isNew} resumed={!wasPlaying} -> popup");
                    ShowPopup();
                }
                else if (!t.Playing && current == State.Music && !hovered)
                {
                    musicTimer.Stop();
                    Show(State.Idle);
                }
            }
            else
            {
                // Keep trackKey: a late echo of the closed track must still
                // compare as the same song, not as a new one.
                musicEndedAt = DateTime.UtcNow;
                musicTimer.Stop();
                progressTick.Stop();
                RefreshIdleMode();
                if (current == State.Music) Show(State.Idle);
            }
        });
    }

    private static TimeSpan ClampPos(TimeSpan p, TimeSpan d)
    {
        if (p < TimeSpan.Zero) return TimeSpan.Zero;
        if (d > TimeSpan.Zero && p > d) return d;
        return p;
    }

    private static string FriendlyApp(string id)
    {
        if (id.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (id.Contains("chrome", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (id.Contains("edge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (id.Contains("firefox", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        var parts = id.Split('.'); return parts.Length > 0 ? parts[^1] : id;
    }

    private void UpdateProgress()
    {
        if (track == null || !track.Playing) { progressTick.Stop(); return; }
        var now = DateTime.UtcNow;
        // Monotonic local clock: always moves forward while playing, never jumps back.
        shown = ClampPos(shown + (now - lastTick), dur);
        lastTick = now;
        UpdateProgressText();
    }

    private void UpdateProgressText()
    {
        if (track == null) return;
        // Only touch text for the view that is actually on screen.
        if (MusicView.Visibility == Visibility.Visible)
        {
            double total = Math.Max(1, dur.TotalSeconds);
            double targetVal = Math.Clamp(shown.TotalSeconds / total * 100, 0, 100);
            if (track.Playing && Math.Abs(Progress.Value - targetVal) > 0.05)
            {
                // Glide the bar instead of stepping it 4x/sec.
                Progress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty,
                    new DoubleAnimation(targetVal, ScaledMs(300)));
            }
            else Progress.Value = targetVal;
            PosText.Text = MediaService.Fmt(shown);
            DurText.Text = MediaService.Fmt(dur);
        }
        if (track.Playing && IdleView.Visibility == Visibility.Visible) UpdateMiniLeft();
    }

    /// <summary>Swaps the play/pause button between Lucide vector icons.</summary>
    private void SetPlayIcon(bool playing)
    {
        PlayBtn.Content = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource(playing ? "LucidePause" : "LucidePlay"),
            Stroke = System.Windows.Media.Brushes.White,
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
        };
    }

    private async void Play_Click(object s, RoutedEventArgs e) { forceSnapUntil = DateTime.UtcNow.AddSeconds(3); await media.ToggleAsync(); }
    private async void Next_Click(object s, RoutedEventArgs e) { forceSnapUntil = DateTime.UtcNow.AddSeconds(3); await media.NextAsync(); }
    private async void Prev_Click(object s, RoutedEventArgs e) { forceSnapUntil = DateTime.UtcNow.AddSeconds(3); await media.PrevAsync(); }

    // ---- notifications ----
    public void PreviewNotification() => OnNotif(new IslandNotification(
        "Preview App", "Hello from tag", "This is how notifications will look.", DateTime.Now), force: true);

    private void OnNotif(IslandNotification n, bool force = false)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnNotif(n, force)); return; }
        Dbg.Log($"island received app=[{n.AppName}] title=[{n.Title}]");
        if (!SettingsStore.Current.NotificationsEnabled && !force) return;
        // The prompt shares this view and the caller is blocked on it, so a
        // plain notification has to wait its turn.
        if (promptActive) { Dbg.Log("notification dropped: prompt pending"); return; }
        // Only a live session shows the island — unless this is an explicit
        // preview, which wakes it so the user can actually see it.
        if (!popupShown)
        {
            if (!force) { Dbg.Log("notification suppressed: island is hidden"); return; }
            ShowPopup();
        }
        NotifApp.Text = n.AppName;
        NotifTitle.Text = string.IsNullOrWhiteSpace(n.Title) ? "(no title)" : n.Title;
        NotifBody.Text = n.Body;
        NotifLetter.Text = string.IsNullOrEmpty(n.AppName) ? "✉" : n.AppName.Trim()[..1].ToUpper();
        Show(State.Notification);
        notifTimer.Stop(); notifTimer.Start();
        // Popup mode: the 5 s hide clock keeps running (or paused only by
        // hover), so a notification never extends the popup lifetime.
    }

    // ---- CLI prompts (PromptServer -> island) ----
    private bool promptActive;
    private string? promptId;
    private PromptRequest? activePrompt;

    /// <summary>Shows an incoming CLI question. PromptServer raises this from
    /// any thread, so it always hops to the dispatcher first.</summary>
    private void ShowPrompt(PromptRequest r)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => ShowPrompt(r)); return; }
        // Turned off (or island disabled) between the POST and now: release the
        // caller immediately so it can fall back to its own prompt.
        if (!SettingsStore.Current.PromptsEnabled || !SettingsStore.Current.IslandEnabled)
        {
            PromptServer.Complete(r.Id, "unavailable");
            return;
        }
        Dbg.Log($"prompt arrived id={r.Id} app=[{r.App}] title=[{r.Title}]");
        promptActive = true; promptId = r.Id; activePrompt = r;

        PrApp.Text = r.App;
        PrTitle.Text = r.Title;
        PrBody.Text = r.Message;

        // First two choices become a tick and a cross, side by side; anything
        // beyond that keeps its label so a four-way question still reads.
        PrActions.Children.Clear();
        for (int i = 0; i < r.Actions.Length; i++)
        {
            var a = r.Actions[i];
            var actionId = a.Id;
            System.Windows.Controls.Button b;
            if (i == 0 || i == 1)
            {
                b = new System.Windows.Controls.Button
                {
                    Content = i == 0 ? "✓" : "✕",
                    Style = (Style)FindResource("PromptIconBtn"),
                    ToolTip = a.Label,
                    Background = (System.Windows.Media.Brush)FindResource(i == 0 ? "IslandGreen" : "PromptRed"),
                    Foreground = i == 0 ? System.Windows.Media.Brushes.Black : System.Windows.Media.Brushes.White,
                };
            }
            else
            {
                b = new System.Windows.Controls.Button { Content = a.Label, Style = (Style)FindResource("PromptBtn") };
            }
            b.Click += (_, _) => PromptServer.Complete(r.Id, actionId);
            PrActions.Children.Add(b);
        }

        // A prompt always wakes the island: the caller is blocked on it.
        if (!popupShown) ShowPopup();
        Show(State.Prompt);
        // Belt and braces: no clock may run while an answer is pending.
        popupHide.Stop(); notifTimer.Stop();
    }

    private void OnPromptFinished(string id)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnPromptFinished(id)); return; }
        if (id != promptId) return; // a queued prompt we never displayed
        promptActive = false; promptId = null; activePrompt = null;
        PrActions.Children.Clear();
        if (popupShown) { ShowForTrackOrIdle(); RestartHideClock(); } // normal 5 s, then it leaves
        else ResetToCompact();
    }

    private void ShowForTrackOrIdle()
    {
        if (track != null && track.Playing) Show(State.Music);
        else Show(State.Idle);
    }

    private void HoverExpand(bool hover)
    {
        hovered = hover;
        // Popup session: hovering pauses the clock; leaving gives a fresh 5 s
        // of no hover, whatever view is showing.
        if (popupShown)
        {
            if (hover) popupHide.Stop();
            else RestartHideClock();
        }
        AnimateHoverChrome(hover);
        if (hover)
        {
            musicTimer.Stop();
            if (current == State.Notification || current == State.Prompt) return;
            if (track != null) { Show(State.Music); return; }
            // Idle hover opens the quick settings menu inside the pill.
            Show(State.Settings);
        }
        else
        {
            if (current == State.Music || current == State.Settings) Show(State.Idle);
        }
    }

    /// <summary>Hover chrome: the pill dips down a few px and a glow layer
    /// fades in over its border. Both stay inside the fixed window bounds.</summary>
    private void AnimateHoverChrome(bool hover)
    {
        try
        {
            var dur = ScaledMs(240);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            HoverDip.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(HoverDip.Y, hover ? 5 : 0, dur) { EasingFunction = ease });
            PillGlow.BeginAnimation(OpacityProperty,
                new DoubleAnimation(PillGlow.Opacity, hover ? 1 : 0, dur) { EasingFunction = ease });
        }
        catch (Exception ex) { Dbg.Log("hover chrome failed: " + ex.Message); }
    }

    // ---- state + smooth morph animation ----
    // Two-beat transition: the outgoing view fades, then the pill morphs while
    // the new view fades and rises in over the same duration.
    // Atomic (one view visible at a time) + generation-guarded, so hover spam
    // can only ever redirect the motion, never stack or strand it.
    private int animGen;  // invalidates stale fade completions
    private int morphGen; // guards the size-animation release below
    private readonly DispatcherTimer idleDefer = new() { Interval = TimeSpan.FromMilliseconds(140) };

    private void Show(State s)
    {
        // Collapse is lightly debounced: a short linger kills rapid
        // Music<->Idle strobing without making minimize feel sluggish.
        if (s == State.Idle && current != State.Idle)
        {
            idleDefer.Stop(); idleDefer.Start();
            return;
        }
        idleDefer.Stop();
        DoShow(s);
    }

    private void DoShow(State s)
    {
        if (current == s) return;
        int g = ++animGen;
        var from = FrontView();
        current = s;
        if (from == null) { SwapFinal(s); return; }
        from.BeginAnimation(OpacityProperty, null);
        // Outgoing view: quick plain fade; no drift, so only one motion runs.
        var fadeOut = new DoubleAnimation(from.Opacity, 0, ScaledMs(90))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fadeOut.Completed += (_, _) =>
        {
            if (g != animGen) return; // superseded by a newer transition
            SwapFinal(s);
        };
        from.BeginAnimation(OpacityProperty, fadeOut);
    }

    private FrameworkElement? FrontView()
    {
        if (IdleView.Visibility == Visibility.Visible) return IdleView;
        if (MusicView.Visibility == Visibility.Visible) return MusicView;
        if (SettingsView.Visibility == Visibility.Visible) return SettingsView;
        if (NotifView.Visibility == Visibility.Visible) return NotifView;
        if (PromptView.Visibility == Visibility.Visible) return PromptView;
        return null;
    }

    private void SwapFinal(State s)
    {
        var target = ViewOf(s);
        foreach (var v in Views())
        {
            v.Visibility = v == target ? Visibility.Visible : Visibility.Collapsed;
            if (v != target) ResetView(v);
        }
        target.Opacity = 0;
        UpdateProgressText();
        MorphToContent(animateContent: true);
    }

    private FrameworkElement ViewOf(State s) => s switch
    {
        State.Idle => IdleView, State.Music => MusicView, State.Settings => SettingsView,
        State.Prompt => PromptView, _ => NotifView
    };

    /// <summary>
    /// Smoothly morphs the pill between sizes instead of jumping. The window
    /// keeps a fixed transparent size (alpha-0 areas do not catch the mouse),
    /// so only the centered PillWrap is resized inside it. That avoids resizing
    /// and moving a layered window every frame, which is what stutters.
    /// Restart-safe: a newer morph takes over at the current size, and only
    /// the newest completion releases the explicit size.
    /// </summary>
    private void MorphToContent(bool animateContent = false)
    {
        if (!IsLoaded)
        {
            if (animateContent) ViewOf(current).Opacity = 1;
            return;
        }

        double fromW = PillWrap.ActualWidth, fromH = PillWrap.ActualHeight;
        if (fromW <= 0 || fromH <= 0) return;

        ++morphGen;
        // Take over from any running morph, keeping the size we are at now.
        PillWrap.BeginAnimation(WidthProperty, null);
        PillWrap.BeginAnimation(HeightProperty, null);
        PillWrap.Width = fromW; PillWrap.Height = fromH;

        // Target = the pill's own desired size, capped by PillWrap.MaxWidth
        // (which keeps the scaled pill inside the window); PillWrap's layout
        // transform applies the island scale.
        double maxW = double.IsNaN(PillWrap.MaxWidth) ? double.PositiveInfinity : PillWrap.MaxWidth;
        Pill.Measure(new System.Windows.Size(maxW, double.PositiveInfinity));
        double toW = Math.Min(Pill.DesiredSize.Width, maxW);
        double toH = Pill.DesiredSize.Height;

        // Already there: skip the animation entirely (avoids restart flicker).
        if (Math.Abs(fromW - toW) < 0.5 && Math.Abs(fromH - toH) < 0.5)
        {
            if (animateContent) MorphReveal(ViewOf(current), ScaledMs(280));
            EndMorph();
            return;
        }

        // Expand eases out without overshoot, so growth stays monotonic.
        // Minimize eases in-out so it settles gently.
        bool expanding = toW > fromW + 0.5 || toH > fromH + 0.5;
        var dur = ScaledMs(expanding ? 360 : 280);
        EasingFunctionBase ease = expanding
            ? new CubicEase { EasingMode = EasingMode.EaseOut }
            : new CubicEase { EasingMode = EasingMode.EaseInOut };
        int mg = morphGen;
        var wAnim = new DoubleAnimation(fromW, toW, dur) { EasingFunction = ease };
        var hAnim = new DoubleAnimation(fromH, toH, dur) { EasingFunction = ease };
        // Width and height share one duration and easing, so they finish
        // together; one completion releases both.
        wAnim.Completed += (_, _) =>
        {
            if (mg != morphGen) return; // superseded: a newer morph owns the size
            EndMorph();
        };
        PillWrap.BeginAnimation(WidthProperty, wAnim);
        PillWrap.BeginAnimation(HeightProperty, hAnim);

        if (animateContent) MorphReveal(ViewOf(current), dur);
    }

    /// <summary>Releases the explicit pill size back to auto-size.</summary>
    private void EndMorph()
    {
        PillWrap.BeginAnimation(WidthProperty, null);
        PillWrap.BeginAnimation(HeightProperty, null);
        PillWrap.Width = double.NaN; PillWrap.Height = double.NaN;
    }

    /// <summary>Entrance for the incoming view: fades in while rising into
    /// place over the same duration as the pill morph. SwapFinal already
    /// cleared the target's opacity, so the fade starts dark.</summary>
    private void MorphReveal(FrameworkElement v, TimeSpan dur)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var shift = ShiftOf(v);
        v.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        // The rise is skipped without GPU compositing: translate+fade+resize
        // at once is what stutters most in software rendering.
        if (shift != null && !FastAnims)
        {
            double rise = v == IdleView ? 4 : 8;
            shift.BeginAnimation(TranslateTransform.YProperty, null);
            shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(rise, 0, dur) { EasingFunction = ease });
        }
        else shift?.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private TranslateTransform? ShiftOf(FrameworkElement v)
    {
        if (v == IdleView) return IdleShift;
        if (v == MusicView) return MusicShift;
        if (v == SettingsView) return SettingsShift;
        if (v == NotifView) return NotifShift;
        if (v == PromptView) return PromptShift;
        return null;
    }

    private void AnimateIn()
    {
        Opacity = 0;
        var f = new DoubleAnimation(0, 1, ScaledMs(450)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        BeginAnimation(OpacityProperty, f);
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
    private const int HOTKEY_ID = 0xD171;
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;

    protected override void OnClosed(EventArgs e)
    {
        try { UnregisterHotKey(new WindowInteropHelper(this).Handle, HOTKEY_ID); } catch { }
        cts.Cancel(); media.Dispose(); base.OnClosed(e);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int n);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int n, int v);
}
