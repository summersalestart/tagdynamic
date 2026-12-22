using System.Windows.Threading;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Forms = System.Windows.Forms;

namespace DynIsland;

internal sealed class DeviceAlerts : IDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly List<DeviceWatcher> watchers = [];
    private (bool plugged, int percent)? previous;
    public event Action<string, string>? Changed;

    public void CheckPower(bool enabled)
    {
        if (!enabled) { previous = null; return; }
        var status = Forms.SystemInformation.PowerStatus;
        if (status.BatteryChargeStatus == Forms.BatteryChargeStatus.Unknown ||
            status.BatteryChargeStatus.HasFlag(Forms.BatteryChargeStatus.NoSystemBattery) ||
            status.PowerLineStatus == Forms.PowerLineStatus.Unknown ||
            status.BatteryLifePercent is < 0 or > 1) return;
        var old = previous;
        bool plugged = status.PowerLineStatus == Forms.PowerLineStatus.Online;
        int percent = (int)Math.Round(status.BatteryLifePercent * 100);
        previous = (plugged, percent);
        if (!plugged && percent <= 20 && (old == null || old.Value.plugged || old.Value.percent > 20 ||
            (old.Value.percent > 10 && percent <= 10)))
            Changed?.Invoke("Low battery", $"{percent}% left · Plug in soon");
        else if (old != null && old.Value.plugged != plugged)
            Changed?.Invoke(plugged ? "Power connected" : "On battery", $"{percent}%");
    }

    public void Bluetooth(bool enabled)
    {
        if (!enabled) { Dispose(); return; }
        if (watchers.Count != 0) return;
        try
        {
            Watch(BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
            Watch(BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
        }
        catch (Exception ex) { Dbg.Log(ex.Message); }
    }

    private void Watch(string filter)
    {
        var watcher = DeviceInformation.CreateWatcher(filter, null, DeviceInformationKind.AssociationEndpoint);
        var names = new Dictionary<string, string>();
        bool ready = false;
        watcher.EnumerationCompleted += (source, _) => dispatcher.InvokeAsync(() => ready = true);
        watcher.Added += (source, device) => dispatcher.InvokeAsync(() =>
        {
            if (!watchers.Contains(source)) return;
            var name = string.IsNullOrWhiteSpace(device.Name) ? "Bluetooth device" : device.Name;
            if (names.TryAdd(device.Id, name) && ready) Changed?.Invoke("Bluetooth connected", name);
        });
        watcher.Removed += (source, device) => dispatcher.InvokeAsync(() =>
        {
            if (watchers.Contains(source) && names.Remove(device.Id, out var name) && ready)
                Changed?.Invoke("Bluetooth disconnected", name);
        });
        watchers.Add(watcher);
        watcher.Start();
    }

    public void Dispose()
    {
        foreach (var w in watchers)
            try { w.Stop(); } catch (Exception ex) { Dbg.Log(ex.Message); }
        watchers.Clear();
    }
}
