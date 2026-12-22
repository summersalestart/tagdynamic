using System.Windows;
using System.Windows.Input;

namespace DynIsland;

public partial class SettingsWindow : Window
{
    private readonly MainWindow island;
    public SettingsWindow(MainWindow island)
    {
        this.island = island;
        InitializeComponent();
        var s = SettingsStore.Current;
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        ThemeChoice.ItemsSource = new[] { "AMOLED", "Glass", "Minimal", "Accent" };
        ThemeChoice.SelectedItem = s.Theme;
        if (ThemeChoice.SelectedIndex < 0) ThemeChoice.SelectedIndex = 0;
        Display.Items.Add("Primary display");
        Display.SelectedIndex = 0;
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            monitors.Add(screen.DeviceName);
            int i = Display.Items.Add($"{screen.DeviceName.Split('\\')[^1]}   {screen.Bounds.Width} × {screen.Bounds.Height}");
            if (s.Monitor == screen.DeviceName) Display.SelectedIndex = i;
        }
        SyncAppearance(s);
        SyncSwitches(s);
        S_Speed.Value = s.AnimationSpeed;
        T_Hotkey.Text = MainWindow.HotkeyText(s.HotkeyMods, s.HotkeyVk);
        T_Popup.Text = s.PopupSeconds.ToString();
        T_Loc.Text = s.ManualLocation;
        T_Refresh.Text = s.WeatherRefreshMinutes.ToString();
        T_NotifSec.Text = s.NotificationSeconds.ToString();
        T_TimerMin.Text = s.TimerMinutes.ToString();
        T_Work.Text = s.WorkMinutes.ToString();
        T_Break.Text = s.BreakMinutes.ToString();
        C_IslandEnabled.IsChecked = s.IslandEnabled;
        C_HideFullscreen.IsChecked = s.HideFullscreen;
        C_AlbumColors.IsChecked = s.AlbumColors;
        C_Visualizer.IsChecked = s.Visualizer;
        C_Lyrics.IsChecked = s.Lyrics;
        C_VolumeHud.IsChecked = s.VolumeHud;
        C_WheelVolume.IsChecked = s.WheelVolume;
        C_BatteryAlerts.IsChecked = s.BatteryAlerts;
        C_BluetoothAlerts.IsChecked = s.BluetoothAlerts;
        C_MicIndicator.IsChecked = s.MicIndicator;
        C_AutoLocation.IsChecked = s.AutoLocation;
        C_CheckUpdates.IsChecked = s.CheckUpdates;
    }

    internal void SyncAppearance(AppSettings s)
    {
        S_Scale.Value = s.IslandScale;
        S_Opacity.Value = s.IslandOpacity;
    }

    internal void SyncSwitches(AppSettings s)
    {
        C_ShowTime.IsChecked = s.ShowTime;
        C_Use24Hour.IsChecked = s.Use24Hour;
        C_ShowSeconds.IsChecked = s.ShowSeconds;
        C_ShowControls.IsChecked = s.ShowControls;
        C_NotificationsEnabled.IsChecked = s.NotificationsEnabled;
        C_ShowWeather.IsChecked = s.ShowWeather;
        C_UseFahrenheit.IsChecked = s.UseFahrenheit;
    }

    private readonly List<string> monitors = [""];
    private readonly CancellationTokenSource lifetime = new();

    protected override void OnClosed(EventArgs e)
    {
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }

    private void Shelf_Click(object sender, RoutedEventArgs e) => island.OpenShelf();
    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        button.IsEnabled = false;
        UpdateStatus.Text = "Checking GitHub…";
        try { UpdateStatus.Text = (await OnlineServices.CheckAsync(lifetime.Token)).message; }
        catch (OperationCanceledException) { }
        finally { button.IsEnabled = true; }
    }

    private void Releases_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(OnlineServices.Releases) { UseShellExecute = true }); }
        catch { UpdateStatus.Text = OnlineServices.Releases; }
    }

    private void Error(int tab, string text)
    {
        Sections.SelectedIndex = tab;
        T_HotkeyStatus.Text = text;
    }

    private static bool Valid(string input, int min, int max, out int value) =>
        int.TryParse(input, out value) && value >= min && value <= max;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var s = SettingsStore.Current;
        if (!MainWindow.TryParseHotkey(T_Hotkey.Text, out uint hm, out uint hk))
        { Error(0, "Use a modifier and a letter, digit or function key, e.g. Ctrl+Shift+D."); return; }
        if (!Valid(T_Popup.Text, 1, 60, out int popup))
        { Error(0, "Enter 1–60 seconds."); return; }
        if (!Valid(T_NotifSec.Text, 2, 30, out int notification))
        { Error(3, "Enter 2–30 seconds."); return; }
        if (!Valid(T_Refresh.Text, 5, 180, out int refresh))
        { Error(4, "Enter 5–180 minutes."); return; }
        if (C_ShowWeather.IsChecked == true && C_AutoLocation.IsChecked != true && string.IsNullOrWhiteSpace(T_Loc.Text))
        { Error(4, "Enter a city or coordinates."); return; }
        if (!Valid(T_Work.Text, 1, 120, out int work) || !Valid(T_Break.Text, 1, 120, out int rest))
        { Error(5, "Enter 1–120 minutes per session."); return; }
        if ((s.HotkeyMods, s.HotkeyVk) != (hm, hk))
        {
            var old = (s.HotkeyMods, s.HotkeyVk);
            (s.HotkeyMods, s.HotkeyVk) = (hm, hk);
            island.ReloadHotkey();
            if (!island.HotkeyActive)
            {
                (s.HotkeyMods, s.HotkeyVk) = old;
                island.ReloadHotkey();
                Error(0, "Shortcut unavailable. Choose a different one.");
                return;
            }
        }
        s.Monitor = monitors[Display.SelectedIndex];
        s.Theme = ThemeChoice.SelectedItem as string ?? "AMOLED";
        s.AnimationSpeed = S_Speed.Value;
        s.IslandScale = S_Scale.Value;
        s.IslandOpacity = S_Opacity.Value;
        s.PopupSeconds = popup;
        s.NotificationSeconds = notification;
        s.WorkMinutes = work;
        s.BreakMinutes = rest;
        s.WeatherRefreshMinutes = refresh;
        s.ManualLocation = T_Loc.Text.Trim();
        s.IslandEnabled = C_IslandEnabled.IsChecked == true;
        s.HideFullscreen = C_HideFullscreen.IsChecked == true;
        s.ShowTime = C_ShowTime.IsChecked == true;
        s.Use24Hour = C_Use24Hour.IsChecked == true;
        s.ShowSeconds = C_ShowSeconds.IsChecked == true;
        s.ShowControls = C_ShowControls.IsChecked == true;
        s.AlbumColors = C_AlbumColors.IsChecked == true;
        s.Visualizer = C_Visualizer.IsChecked == true;
        s.Lyrics = C_Lyrics.IsChecked == true;
        s.VolumeHud = C_VolumeHud.IsChecked == true;
        s.WheelVolume = C_WheelVolume.IsChecked == true;
        s.BatteryAlerts = C_BatteryAlerts.IsChecked == true;
        s.BluetoothAlerts = C_BluetoothAlerts.IsChecked == true;
        s.MicIndicator = C_MicIndicator.IsChecked == true;
        s.NotificationsEnabled = C_NotificationsEnabled.IsChecked == true;
        s.ShowWeather = C_ShowWeather.IsChecked == true;
        s.UseFahrenheit = C_UseFahrenheit.IsChecked == true;
        s.AutoLocation = C_AutoLocation.IsChecked == true;
        s.CheckUpdates = C_CheckUpdates.IsChecked == true;
        // Accept either "City Name" or explicit "lat, lon" coordinates.
        s.ManualLat = double.NaN; s.ManualLon = double.NaN;
        if (!s.AutoLocation)
        {
            var parts = s.ManualLocation.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2
                && double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lat)
                && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lon)
                && lat >= -90 && lat <= 90 && lon >= -180 && lon <= 180)
            { s.ManualLat = lat; s.ManualLon = lon; }
        }
        SettingsStore.Save();
        island.ApplySettings();
        Close();
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_Drag(object sender, MouseButtonEventArgs e)
    {
        try { if (e.ChangedButton == MouseButton.Left) DragMove(); } catch { }
    }
    private void TimerStart_Click(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(T_TimerMin.Text, out double m) && m >= 1 && m <= 1440)
        {
            island.StartTimer(TimeSpan.FromMinutes(m));
            T_TimerStatus.Text = $"Timer running: {m} min.";
        }
        else T_TimerStatus.Text = "Enter 1–1440 minutes.";
    }
    private void TimerCancel_Click(object sender, RoutedEventArgs e)
    {
        island.CancelTimer();
        T_TimerStatus.Text = "Timer cancelled.";
    }
}
