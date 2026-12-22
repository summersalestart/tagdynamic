using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Windows.Input;
using Microsoft.Win32;

namespace DynIsland;

public partial class MainWindow : Window
{
    private enum State { Idle, Music, Notification, Settings }
    private State current = State.Idle;
    private readonly FrameworkElement[] views;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer progressTick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer notifTimer = new();
    private readonly DispatcherTimer musicTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    // Hover intent: swallows edge jitter so rapid in/out can't spam transitions.
    private readonly DispatcherTimer hoverIn = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly DispatcherTimer hoverOut = new() { Interval = TimeSpan.FromMilliseconds(220) };
    // Popup mode: the island stays hidden until something wakes it (hotkey,
    // new music, preview). It then hides after the chosen interval, whatever card is
    // showing (settings, music, notification). Hovering holds it open; when
    // the pointer leaves, a fresh countdown starts.
    private readonly DispatcherTimer popupHide = new();
    private bool popupShown;   // transient session flag (popup mode only)
    private readonly WeatherService weather = new();
    private MediaService? media;
    private NotificationService? notifs;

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
        views = [IdleView, MusicView, SettingsView, NotifView];
        PillWrap.LayoutTransform = islandScale;
        InitializeFeatures();
        weather.Updated += UpdateWeather;
        // Discard timers that elapsed while the app was closed without ringing on launch.
        if (countdown.TryFinish(DateTime.UtcNow)) SettingsStore.Save();
        ApplySettings();
        syncUi = false;
        // Popup mode starts invisible: nothing to render until the hotkey pops it up.
        if (!WantVisible) { BeginAnimation(OpacityProperty, null); Opacity = 0; }
        PositionTopCenter();
        SystemEvents.DisplaySettingsChanged += DisplaysChanged;
        SystemEvents.TimeChanged += TimeChanged;

        clock.Tick += (_, _) =>
        {
            if (popupShown && !CanShow()) HidePopup();
            UpdateClock();
        };
        ScheduleClock();

        // The 1 Hz clock handles time labels. Only synced lyrics need faster updates.
        progressTick.Tick += (_, _) =>
        {
            if (lyrics != null && track?.Playing == true)
                UpdateLyric(ClampPos(shown + (DateTime.UtcNow - lastTick), dur));
        };
        // Sliders preview live in ValueChanged and save once on mouse release.
        foreach (var sl in new System.Windows.Controls.Slider[] { P_Scale, P_Opacity })
            sl.PreviewMouseLeftButtonUp += (_, _) => SaveSliderSettings();

        notifTimer.Tick += (_, _) => { notifTimer.Stop(); ShowForTrackOrIdle(); };
        musicTimer.Tick += (_, _) =>
        {
            musicTimer.Stop();
            // Settle back to the compact song pill while music keeps playing.
            if (!hovered && current == State.Music && track?.Playing == true)
                Show(State.Idle);
        };

        Loaded += (_, _) =>
        {
            MakeOverlay();
            // Popup mode: invisible from the very first frame (no flash at startup).
            if (!WantVisible) { BeginAnimation(OpacityProperty, null); Opacity = 0; Visibility = Visibility.Hidden; }
            PositionTopCenter();
            ConfigureMedia();
            Dbg.Log($"render tier={RenderCapability.Tier >> 16} fastAnims={FastAnims}");
            if (WantVisible) AnimateIn();
        };
        popupHide.Tick += (_, _) => { popupHide.Stop(); Dbg.Log("popup auto-hide"); HidePopup(); };
        MouseEnter += (_, _) => { hoverOut.Stop(); hoverIn.Stop(); hoverIn.Start(); };
        MouseLeave += (_, _) => { hoverIn.Stop(); hoverOut.Stop(); hoverOut.Start(); };
        hoverIn.Tick += (_, _) => { hoverIn.Stop(); Dbg.Log("hover in"); HoverExpand(true); };
        hoverOut.Tick += (_, _) => { hoverOut.Stop(); Dbg.Log("hover out"); HoverExpand(false); };
        idleDefer.Tick += (_, _) => { idleDefer.Stop(); DoShow(State.Idle); };
    }

    public void ApplySettings()
    {
        var s = SettingsStore.Current;
        // Disabling the island drops any live session.
        if (!s.IslandEnabled && popupShown) HidePopup();
        else UpdateVisibility();
        ApplyAppearance();
        if (IsLoaded || media != null) ConfigureMedia();
        ApplyFeatures();
        notifTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(s.NotificationSeconds, 2, 30));
        var btnVis = s.ShowControls ? Visibility.Visible : Visibility.Collapsed;
        PrevBtn.Visibility = PlayBtn.Visibility = NextBtn.Visibility = btnVis;
        ArtImage.Source = track?.Art;
        if (s.IslandEnabled && s.NotificationsEnabled)
        {
            if (notifs == null)
            {
                notifs = new NotificationService { Visible = popupShown };
                notifs.Arrived += n => OnNotif(n);
                _ = notifs.StartAsync();
            }
        }
        else
        {
            notifs?.Dispose();
            notifs = null;
        }
        ReloadHotkey();
        weather.ApplySettings(s);
        RefreshIdleMode();
        clockSlot = -1;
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
        // widest card.
        double winW = double.IsNaN(Width) ? MaxWindowWidth : Width;
        double scale = Math.Min(s.IslandScale, winW / MaxPillWidth);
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
        dashboard?.SyncSwitches(s);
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
        dashboard?.SyncAppearance(Options);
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
        // during a visible session must not extend the configured interval.
        if (popupShown || !CanShow()) return;
        popupShown = true;
        UpdateClock();
        if (notifs != null) notifs.Visible = true;
        Dbg.Log("ShowPopup: session started");
        RestartHideClock();
        UpdateVisibility();
        UpdateProgressText();
    }

    /// <summary>Starts a fresh countdown unless the pointer is on
    /// the island. The countdown ignores which view is showing: settings,
    /// music and notification cards do not pause or extend it.</summary>
    private void RestartHideClock()
    {
        popupHide.Stop();
        if (popupShown && !hovered) popupHide.Start();
    }

    private void HidePopup()
    {
        popupShown = false;
        ScheduleClock();
        if (notifs != null) notifs.Visible = false;
        volumeTimeout.Stop();
        VolumeRow.Visibility = Visibility.Collapsed;
        StopProgress();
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
        // The next media event or popup catches up from lastTick.
        animGen++; morphGen++;
        current = State.Idle;
        foreach (var v in views)
        {
            v.Visibility = v == IdleView ? Visibility.Visible : Visibility.Collapsed;
            ResetView(v);
        }
        HoverDip.BeginAnimation(TranslateTransform.YProperty, null);
        HoverDip.Y = 0;
        PillWrap.BeginAnimation(WidthProperty, null);
        PillWrap.BeginAnimation(HeightProperty, null);
        PillWrap.Width = double.NaN; PillWrap.Height = double.NaN;
        StopProgress();
    }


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
    private const double MaxWindowWidth = 800, MaxWindowHeight = 416;
    private const double MaxPillWidth = 560;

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
            var screen = TargetScreen();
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
    private bool trayVisible;
    private long clockSlot = -1;

    public void TrayVisible(bool visible)
    {
        trayVisible = visible;
        if (visible) UpdateClock();
        else ScheduleClock();
    }

    private void TimeChanged(object? sender, EventArgs e) =>
        Dispatcher.InvokeAsync(() => { if (!closed) UpdateClock(); });

    private void ScheduleClock()
    {
        var delay = countdown.NextTick(DateTime.UtcNow, popupShown, trayVisible);
        if (closed || delay == null) { clock.Stop(); return; }
        clock.Interval = delay.Value;
        clock.Start();
    }

    private void UpdateClock()
    {
        if (popupShown)
        {
            if (track?.Playing == true)
            {
                AdvancePosition();
                UpdateProgressText();
            }
            var now = DateTime.Now;
            var slot = now.Ticks / (!Options.ShowTime ? TimeSpan.TicksPerDay :
                Options.ShowSeconds ? TimeSpan.TicksPerSecond : TimeSpan.TicksPerMinute);
            if (slot != clockSlot)
            {
                clockSlot = slot;
                string format = Options.Use24Hour ? (Options.ShowSeconds ? "HH:mm:ss" : "HH:mm")
                    : (Options.ShowSeconds ? "h:mm:ss tt" : "h:mm tt");
                ClockText.Text = now.ToString(Options.ShowTime ? format : "ddd d MMM");
            }
        }
        if (countdown.Active) UpdateTimer();
        ScheduleClock();
    }

    private void UpdateWeather(WeatherInfo w)
    {
        string key = WeatherIconKey(w.Condition);
        RefreshIdleMode();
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
        bool showWx = weather.Last != null && !playing;
        MiniMusic.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        WeatherGroup.Visibility = showWx ? Visibility.Visible : Visibility.Collapsed;
        MusicDot.Visibility = track != null && !playing ? Visibility.Visible : Visibility.Collapsed;
        if (playing && track != null)
        {
            MiniTitle.Text = string.IsNullOrWhiteSpace(track.Title) ? "Unknown title" : track.Title;
            if (popupShown) UpdateMiniLeft();
        }
    }

    private long lastLeft = -1, lastPosition = -1, lastDuration = -1;
    private void UpdateMiniLeft()
    {
        if (track == null) return;
        var left = dur - shown;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        long seconds = left.Ticks / TimeSpan.TicksPerSecond;
        if (seconds == lastLeft) return;
        lastLeft = seconds;
        MiniLeft.Text = "−" + MediaService.Fmt(left);
    }

    // ---- countdown timer (native island timer: Windows exposes no API
    // for the Clock app's timers, so the island runs its own) ----
    private readonly Countdown countdown = new(SettingsStore.Current);
    public event Action? TimerChanged;
    public bool IsTimerPaused => countdown.Paused;
    public bool HasTimer => countdown.Active;
    public string TimerDisplay => TimerText.Text;

    public void StartFocus()
    {
        countdown.StartFocus(DateTime.UtcNow);
        SaveTimer();
        DeviceNotice(countdown.Phase, $"{Options.WorkMinutes} minutes · Timer controls in the tray");
    }

    public void StartTimer(TimeSpan duration)
    {
        if (countdown.Start(duration, DateTime.UtcNow)) SaveTimer();
    }

    public void ToggleTimerPause()
    {
        if (countdown.TogglePause(DateTime.UtcNow)) SaveTimer();
    }

    public void CancelTimer()
    {
        countdown.Cancel();
        SaveTimer();
    }

    private void SaveTimer()
    {
        SettingsStore.Save();
        UpdateTimer();
        ScheduleClock();
        if (popupShown) MorphToContent();
    }

    private void UpdateTimer()
    {
        var now = DateTime.UtcNow;
        string phase = countdown.Remaining(now) == TimeSpan.Zero ? countdown.Phase : "";
        if (countdown.AdvanceFocus(now))
        {
            SettingsStore.Save();
            DeviceNotice(countdown.Phase, $"{Options.TimerMinutes} minutes · {phase} complete");
        }
        if (countdown.TryFinish(now))
        {
            SettingsStore.Save();
            MiniTitle.MaxWidth = 170;
            WeatherCond.MaxWidth = 150;
            TimerGroup.Visibility = Visibility.Collapsed;
            if (trayVisible) TimerChanged?.Invoke();
            FinishTimer(phase.Length != 0);
            return;
        }
        MiniTitle.MaxWidth = countdown.Active ? 96 : 170;
        WeatherCond.MaxWidth = countdown.Active ? 78 : 150;
        TimerGroup.Visibility = countdown.Active ? Visibility.Visible : Visibility.Collapsed;
        if (countdown.Active)
        {
            // Round up so the final second reads 0:01 all the way to the alarm.
            var seconds = Math.Ceiling(countdown.Remaining(now).TotalSeconds);
            string label = countdown.Phase;
            TimerText.Text = (label.Length > 0 ? label + "  " : "") + (countdown.Paused ? "Paused " : "") + MediaService.Fmt(TimeSpan.FromSeconds(seconds));
        }
        if (trayVisible) TimerChanged?.Invoke();
    }

    private void FinishTimer(bool focus)
    {
        _ = Task.Run(() =>
        {
            try { for (int i = 0; i < 3; i++) { Console.Beep(880, 320); Thread.Sleep(180); } } catch { }
        });
        if (!SettingsStore.Current.IslandEnabled) return;
        var total = TimeSpan.FromMinutes(SettingsStore.Current.TimerMinutes);
        OnNotif(new IslandNotification("Timer", focus ? "Focus complete" : "Time’s up",
            focus ? "All four focus sessions finished." : $"Your {MediaService.Fmt(total)} timer finished.", DateTime.Now), force: true);
        RestartHideClock();
    }

    // ---- media ----
    private void ConfigureMedia()
    {
        if (!Options.IslandEnabled)
        {
            media?.Dispose();
            media = null;
            track = null;
            trackKey = "";
            StopProgress();
            return;
        }
        if (media != null) return;
        var source = new MediaService();
        media = source;
        source.Changed += song => OnTrack(source, song);
        _ = source.StartAsync();
    }

    private void OnTrack(MediaService source, TrackInfo? t)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (closed || media != source || (t == null && track == null)) return; // nothing changed
            var previous = track;
            var previousDuration = dur;
            bool wasPlaying = previous?.Playing == true;
            var oldArt = track?.Art;
            if (wasPlaying) AdvancePosition();
            track = t;
            if (t != null)
            {
                // Identity excludes duration: Spotify can report it as 0 briefly
                // or revise it, which must never look like a track change.
                string key = previous != null && previous.Title == t.Title && previous.Artist == t.Artist &&
                    previous.AppId == t.AppId ? trackKey : $"{t.Title}\0{t.Artist}\0{t.AppId}";
                bool isNew = key != trackKey;
                trackKey = key;
                if (isNew || t.Duration > TimeSpan.Zero) dur = t.Duration;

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

                // Pure timeline events need no layout, artwork or service updates.
                if (previous != null && !isNew && wasPlaying == t.Playing && oldArt == t.Art)
                {
                    if (snapped || previousDuration != dur) UpdateProgressText();
                    return;
                }
                if (isNew)
                {
                    SongTitle.Text = string.IsNullOrWhiteSpace(t.Title) ? "Unknown title" : t.Title;
                    SongArtist.Text = string.IsNullOrWhiteSpace(t.Artist) ? FriendlyApp(t.AppId) : t.Artist;
                    SrcText.Text = FriendlyApp(t.AppId);
                }
                if (isNew || oldArt != t.Art)
                {
                    ApplyTheme();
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

                RefreshIdleMode();
                UpdateProgressText();

                // A player that just closed can send one last playing sample.
                // Do not treat that echo as a new play or a resume.
                bool echo = !isNew && (DateTime.UtcNow - musicEndedAt).TotalSeconds < 3;
                if (current != State.Notification && current != State.Settings && t.Playing && !echo && (!wasPlaying || isNew) && CanShow())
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
                ApplyTheme();
                musicTimer.Stop();
                StopProgress();
                ArtImage.Source = null;
                RefreshIdleMode();
                if (current == State.Music) Show(State.Idle);
            }
            SyncAudio();
            SyncLyrics();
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

    private void StopProgress()
    {
        progressTick.Stop();
        if (!PlayedFraction.HasAnimatedProperties) return;
        PlayedFraction.BeginAnimation(ScaleTransform.ScaleXProperty, null);
    }

    private void UpdateLyric(TimeSpan position)
    {
        string line = lyrics?.At(position) ?? "";
        if (LyricLine.Text != line) LyricLine.Text = line;
    }

    private void AdvancePosition()
    {
        var now = DateTime.UtcNow;
        // Monotonic local clock: always moves forward while playing, never jumps back.
        shown = ClampPos(shown + (now - lastTick), dur);
        lastTick = now;
    }

    private void UpdateProgressText()
    {
        if (track == null || !popupShown) return;
        // Only touch text for the view that is actually on screen.
        if (MusicView.Visibility == Visibility.Visible)
        {
            progressTick.IsEnabled = lyrics != null && track.Playing;
            if (lyrics != null) UpdateLyric(shown);

            // The compositor advances a transform for the rest of the song.
            // Re-anchor on a seek, duration change, pause or resume only.
            double total = dur.TotalSeconds;
            double fraction = total > 0 ? Math.Clamp(shown.TotalSeconds / total, 0, 1) : 0;
            long length = dur.Ticks / TimeSpan.TicksPerSecond;
            if (track.Playing && total > 0 && fraction < 1)
            {
                if (!PlayedFraction.HasAnimatedProperties || length != lastDuration ||
                    Math.Abs(PlayedFraction.ScaleX - fraction) * total > 0.5)
                {
                    var glide = new DoubleAnimation(fraction, 1, dur - shown);
                    Timeline.SetDesiredFrameRate(glide, 20);
                    PlayedFraction.BeginAnimation(ScaleTransform.ScaleXProperty, glide);
                }
            }
            else
            {
                if (PlayedFraction.HasAnimatedProperties) PlayedFraction.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                PlayedFraction.ScaleX = fraction;
            }
            long position = shown.Ticks / TimeSpan.TicksPerSecond;
            if (lastPosition != position) PosText.Text = MediaService.Fmt(shown);
            if (lastDuration != length) DurText.Text = MediaService.Fmt(dur);
            lastPosition = position;
            lastDuration = length;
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

    private async void Play_Click(object s, RoutedEventArgs e) { forceSnapUntil = DateTime.UtcNow.AddSeconds(3); if (media != null) await media.ToggleAsync(); }
    private async void Next_Click(object s, RoutedEventArgs e) { forceSnapUntil = DateTime.UtcNow.AddSeconds(3); if (media != null) await media.NextAsync(); }
    private async void Prev_Click(object s, RoutedEventArgs e) { forceSnapUntil = DateTime.UtcNow.AddSeconds(3); if (media != null) await media.PrevAsync(); }

    // ---- notifications ----
    public void PreviewNotification() => OnNotif(new IslandNotification(
        "Preview App", "Hello from DynIsland", "This is how notifications will look.", DateTime.Now), force: true);

    private void OnNotif(IslandNotification n, bool force = false)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnNotif(n, force)); return; }
        if (!SettingsStore.Current.NotificationsEnabled && !force) return;
        // Local alarms and explicit previews can wake a hidden island.
        if (!popupShown)
        {
            if (!force) { Dbg.Log("notification suppressed: island is hidden"); return; }
            ShowPopup();
            if (!popupShown) return;
        }
        NotifApp.Text = n.AppName;
        NotifTitle.Text = string.IsNullOrWhiteSpace(n.Title) ? "(no title)" : n.Title;
        NotifBody.Text = n.Body;
        NotifLetter.BeginAnimation(OpacityProperty, null);
        NotifLetter.Text = string.IsNullOrWhiteSpace(n.AppName) ? "✉" : n.AppName.Trim()[..1].ToUpper();
        Show(State.Notification);
        notifTimer.Stop(); notifTimer.Start();
        // Ordinary Windows notifications do not restart the popup countdown.
    }

    private void ShowForTrackOrIdle()
    {
        if (track != null && track.Playing) Show(State.Music);
        else Show(State.Idle);
    }

    private void HoverExpand(bool hover)
    {
        hovered = hover;
        // Leaving starts a fresh countdown for any card.
        if (popupShown)
        {
            if (hover) popupHide.Stop();
            else RestartHideClock();
        }
        AnimateHoverChrome(hover);
        if (hover)
        {
            musicTimer.Stop();
            if (current == State.Notification) return;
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
        return null;
    }

    private void SwapFinal(State s)
    {
        var target = ViewOf(s);
        foreach (var v in views)
        {
            v.Visibility = v == target ? Visibility.Visible : Visibility.Collapsed;
            if (v != target) ResetView(v);
        }
        target.Opacity = 0;
        if (track?.Playing == true) AdvancePosition();
        UpdateProgressText();
        MorphToContent(animateContent: true);
    }

    private FrameworkElement ViewOf(State s) => s switch
    {
        State.Idle => IdleView, State.Music => MusicView, State.Settings => SettingsView, _ => NotifView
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

        // A short damped spring settles expansion. Keep fades and collapse monotonic.
        bool expanding = toW > fromW + 0.5 || toH > fromH + 0.5;
        var dur = ScaledMs(expanding ? 360 : 280);
        EasingFunctionBase ease = expanding
            ? new ElasticEase { Oscillations = 1, Springiness = 8, EasingMode = EasingMode.EaseOut }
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
        DisposeFeatures();
        StopProgress();
        clock.Stop();
        notifs?.Dispose();
        weather.Dispose();
        media?.Dispose();
        base.OnClosed(e);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int n);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int n, int v);
}
