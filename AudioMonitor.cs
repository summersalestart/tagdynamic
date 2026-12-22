using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using System.Windows.Threading;

namespace DynIsland;

internal sealed class AudioMonitor : IMMNotificationClient, IDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private MMDeviceEnumerator? devices;
    private MMDevice? output;
    private Task captureWork = Task.CompletedTask;
    private WasapiLoopbackCapture? capture;
    private int generation;
    private bool visualize;
    public Spectrum Bands { get; } = new();
    public event Action<float, bool>? VolumeChanged;

    public void Configure(bool enabled, bool showSpectrum)
    {
        if (enabled && devices != null && visualize == showSpectrum) return;
        if (!enabled) { Dispose(); return; }
        visualize = showSpectrum;
        if (devices == null)
        {
            try
            {
                devices = new MMDeviceEnumerator();
                devices.RegisterEndpointNotificationCallback(this);
            }
            catch (Exception ex) { Dbg.Log(ex.Message); }
            Reconnect();
        }
        else QueueCapture(visualize && output != null);
    }

    private void Reconnect()
    {
        Disconnect();
        if (devices == null) return;
        try
        {
            output = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            output.AudioEndpointVolume.OnVolumeNotification += OnVolume;
            if (visualize) QueueCapture(true);
        }
        catch (Exception ex) { Dbg.Log(ex.Message); }
    }

    private void OnVolume(AudioVolumeNotificationData data) =>
        dispatcher.InvokeAsync(() => VolumeChanged?.Invoke(data.MasterVolume, data.Muted));

    public void Adjust(float delta)
    {
        try
        {
            var volume = output?.AudioEndpointVolume;
            if (volume == null) return;
            volume.MasterVolumeLevelScalar = Math.Clamp(volume.MasterVolumeLevelScalar + delta, 0, 1);
        }
        catch (Exception ex) { Dbg.Log(ex.Message); }
    }

    private void QueueCapture(bool start)
    {
        // WASAPI startup and Dispose (which joins the capture thread) can
        // block for an audio buffer. Serialize them away from the WPF thread.
        int request = Interlocked.Increment(ref generation);
        captureWork = captureWork.ContinueWith(_ =>
        {
            if (request != Volatile.Read(ref generation)) return;
            StopCapture();
            if (start) StartCapture();
        }, TaskScheduler.Default);
    }

    private void StartCapture()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var endpoint = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var loop = new WasapiLoopbackCapture(endpoint);
            var format = loop.WaveFormat;
            int step = format.BlockAlign;
            if (format.BitsPerSample != 32 || format.Encoding != WaveFormatEncoding.IeeeFloat)
            {
                loop.Dispose();
                return;
            }
            Bands.Reset();
            loop.DataAvailable += (_, e) =>
            {
                for (int i = 0; i + step <= e.BytesRecorded; i += step)
                {
                    float sample = BitConverter.ToSingle(e.Buffer, i);
                    if (step >= 8) sample = (sample + BitConverter.ToSingle(e.Buffer, i + 4)) / 2;
                    Bands.Add(sample, format.SampleRate);
                }
            };
            capture = loop;
            loop.StartRecording();
        }
        catch (Exception ex) { Dbg.Log(ex.Message); StopCapture(); }
    }

    private void StopCapture()
    {
        var old = capture;
        capture = null;
        try { old?.Dispose(); } catch (Exception ex) { Dbg.Log(ex.Message); }
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia) dispatcher.InvokeAsync(Reconnect);
    }
    public void OnDeviceStateChanged(string id, DeviceState state) { }
    public void OnDeviceAdded(string id) { }
    public void OnDeviceRemoved(string id) { }
    public void OnPropertyValueChanged(string id, PropertyKey key) { }

    private void Disconnect()
    {
        if (output != null && visualize) QueueCapture(false);
        if (output == null) return;
        try { output.AudioEndpointVolume.OnVolumeNotification -= OnVolume; output.Dispose(); }
        catch (Exception ex) { Dbg.Log(ex.Message); }
        output = null;
    }

    public void Dispose()
    {
        Disconnect();
        visualize = false;
        try { devices?.UnregisterEndpointNotificationCallback(this); devices?.Dispose(); }
        catch (Exception ex) { Dbg.Log(ex.Message); }
        devices = null;
    }
}
