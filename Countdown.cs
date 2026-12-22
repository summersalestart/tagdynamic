namespace DynIsland;

/// <summary>Running timers store a UTC deadline. Paused timers store just the time left.</summary>
internal sealed class Countdown(AppSettings settings)
{
    public bool Paused => settings.TimerPausedRemaining.HasValue;
    public bool Active => Paused || settings.TimerEndsAtUtc.HasValue;

    public TimeSpan Remaining(DateTime now)
    {
        var left = settings.TimerPausedRemaining ?? (settings.TimerEndsAtUtc - now) ?? TimeSpan.Zero;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    // Hidden timers need one wakeup at their deadline, not a tick every second.
    public TimeSpan? NextTick(DateTime now, bool islandVisible, bool menuOpen)
    {
        bool running = Active && !Paused;
        if (!running) return islandVisible ? TimeSpan.FromSeconds(1) : null;
        double delay = Math.Clamp(Math.Ceiling(Remaining(now).TotalMilliseconds), 1, 86400000);
        if (islandVisible || menuOpen) delay = Math.Min(delay, 1000);
        return TimeSpan.FromMilliseconds(delay);
    }

    public bool Start(TimeSpan duration, DateTime now)
    {
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(1)) return false;
        Cancel();
        settings.TimerMinutes = duration.TotalMinutes;
        settings.TimerPausedRemaining = null;
        settings.TimerEndsAtUtc = now + duration;
        return true;
    }

    public string Phase => settings.FocusRound is >= 1 and <= 4
        ? $"{(settings.OnBreak ? "Break" : "Focus")} {settings.FocusRound}/4" : "";

    public void StartFocus(DateTime now) => StartPhase(1, false, now);

    private void StartPhase(int round, bool rest, DateTime now)
    {
        var minutes = rest ? settings.BreakMinutes : settings.WorkMinutes;
        Start(TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 120)), now);
        settings.FocusRound = round;
        settings.OnBreak = rest;
    }

    // Advance only while running. Expired timers restored at launch are cleared silently.
    public bool AdvanceFocus(DateTime now)
    {
        if (!Active || Remaining(now) > TimeSpan.Zero || settings.FocusRound is < 1 or >= 4) return false;
        StartPhase(settings.FocusRound + (settings.OnBreak ? 1 : 0), !settings.OnBreak, now);
        return true;
    }

    public bool TogglePause(DateTime now)
    {
        var left = Remaining(now);
        if (left == TimeSpan.Zero) return false;
        if (Paused)
        {
            settings.TimerEndsAtUtc = now + left;
            settings.TimerPausedRemaining = null;
        }
        else
        {
            settings.TimerPausedRemaining = left;
            settings.TimerEndsAtUtc = null;
        }
        return true;
    }

    public void Cancel()
    {
        settings.FocusRound = 0;
        settings.OnBreak = false;
        settings.TimerEndsAtUtc = null;
        settings.TimerPausedRemaining = null;
    }

    public bool TryFinish(DateTime now)
    {
        if (!Active || Remaining(now) > TimeSpan.Zero) return false;
        Cancel();
        return true;
    }
}
