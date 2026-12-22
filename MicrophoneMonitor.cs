using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace DynIsland;

/// <summary>Watch input session state without capturing audio. All Core Audio
/// subscriptions are owned by one asynchronous worker on the MTA thread pool.</summary>
internal sealed class MicrophoneMonitor : IMMNotificationClient, IAudioSessionEventsHandler, IDisposable
{
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly List<MMDevice> inputs = [];
    private readonly List<AudioSessionControl> sessions = [];
    private int rebuild = 1;
    private volatile bool stopped;

    public MicrophoneMonitor(Action<bool> changed) => _ = Task.Run(() => ObserveAsync(changed));

    private async Task ObserveAsync(Action<bool> changed)
    {
        bool active = false;
        MMDeviceEnumerator? enumerator = null;
        try
        {
            while (!stopped)
            {
                bool retry = false;
                try
                {
                    if (Interlocked.Exchange(ref rebuild, 0) != 0)
                    {
                        Clear();
                        if (enumerator == null)
                        {
                            enumerator = new MMDeviceEnumerator();
                            enumerator.RegisterEndpointNotificationCallback(this);
                        }
                        retry = !Subscribe(enumerator);
                    }
                    bool next = sessions.Exists(s => s.State == AudioSessionState.AudioSessionStateActive);
                    if (active != next && !stopped)
                    {
                        active = next;
                        changed(active);
                    }
                }
                catch (Exception ex)
                {
                    Dbg.Log(ex.Message);
                    retry = true;
                    Interlocked.Exchange(ref rebuild, 1);
                }

                // Reconcile infrequently for drivers that miss events. Coalesce USB
                // device changes and session creation bursts before re-enumerating.
                if (!await signal.WaitAsync(retry ? 3000 : 60000).ConfigureAwait(false))
                    Interlocked.Exchange(ref rebuild, 1);
                else if (!stopped && Volatile.Read(ref rebuild) != 0)
                    await Task.Delay(100).ConfigureAwait(false);
            }
        }
        finally
        {
            Clear();
            try { enumerator?.UnregisterEndpointNotificationCallback(this); }
            catch (Exception ex) { Dbg.Log(ex.Message); }
            enumerator?.Dispose();
        }
    }

    private bool Subscribe(MMDeviceEnumerator enumerator)
    {
        bool complete = true;
        foreach (var input in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            inputs.Add(input);
            try
            {
                var manager = input.AudioSessionManager;
                manager.OnSessionCreated += SessionCreated;
                var list = manager.Sessions;
                int count = list.Count;
                for (int i = 0; i < count; i++)
                {
                    var session = list[i];
                    sessions.Add(session);
                    session.RegisterEventClient(this);
                }
            }
            catch (Exception ex)
            {
                // A device may have disappeared during enumeration. Other
                // endpoints can still report activity while it recovers.
                Dbg.Log(ex.Message);
                complete = false;
            }
        }
        return complete;
    }

    private void Clear()
    {
        foreach (var session in sessions)
            try { session.Dispose(); } catch (Exception ex) { Dbg.Log(ex.Message); }
        sessions.Clear();
        foreach (var input in inputs)
        {
            try { input.AudioSessionManager.OnSessionCreated -= SessionCreated; }
            catch (Exception ex) { Dbg.Log(ex.Message); }
            try { input.Dispose(); } catch (Exception ex) { Dbg.Log(ex.Message); }
        }
        inputs.Clear();
    }

    // Callbacks never call back into Core Audio, nor wait for the dispatcher.
    private void Wake(bool topology)
    {
        if (topology) Interlocked.Exchange(ref rebuild, 1);
        if (signal.CurrentCount == 0)
            try { signal.Release(); } catch (SemaphoreFullException) { }
    }

    public void Dispose() { stopped = true; Wake(false); }
    private void SessionCreated(object sender, IAudioSessionControl session) => Wake(true);
    public void OnStateChanged(AudioSessionState state) => Wake(state == AudioSessionState.AudioSessionStateExpired);
    public void OnSessionDisconnected(AudioSessionDisconnectReason reason) => Wake(true);
    public void OnDeviceStateChanged(string id, DeviceState state) => Wake(true);
    public void OnDeviceAdded(string id) => Wake(true);
    public void OnDeviceRemoved(string id) => Wake(true);
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id) { }
    public void OnPropertyValueChanged(string id, PropertyKey key) { }
    public void OnVolumeChanged(float volume, bool muted) { }
    public void OnDisplayNameChanged(string name) { }
    public void OnIconPathChanged(string path) { }
    public void OnChannelVolumeChanged(uint count, IntPtr volumes, uint index) { }
    public void OnGroupingParamChanged(ref Guid id) { }
}
