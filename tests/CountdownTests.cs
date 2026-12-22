using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace DynIsland.Tests;

public class CountdownTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void PausedTimeSurvivesRestartAndDoesNotCountDown()
    {
        var settings = new AppSettings();
        var timer = new Countdown(settings);
        Assert.True(timer.Start(TimeSpan.FromMinutes(1), Start));
        Assert.True(timer.TogglePause(Start.AddSeconds(18)));
        Assert.Null(settings.TimerEndsAtUtc);

        var options = new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
        var json = JsonSerializer.Serialize(settings, options);
        var restored = new Countdown(JsonSerializer.Deserialize<AppSettings>(json, options)!);
        var later = Start.AddDays(2);
        Assert.True(restored.Paused);
        Assert.Equal(TimeSpan.FromSeconds(42), restored.Remaining(later));
        Assert.False(restored.TryFinish(later));
        Assert.True(restored.TogglePause(later));
        Assert.False(restored.TryFinish(later.AddSeconds(41)));
        Assert.True(restored.TryFinish(later.AddSeconds(42)));
        Assert.False(restored.TryFinish(later.AddSeconds(43)));
        Assert.False(restored.Active);
    }

    [Fact]
    public void ExistingDeadlineCanFinishButCannotBePausedAfterExpiry()
    {
        var timer = new Countdown(new AppSettings { TimerEndsAtUtc = Start });
        Assert.False(timer.TogglePause(Start));
        Assert.True(timer.TryFinish(Start));
        Assert.Equal(TimeSpan.Zero, timer.Remaining(Start.AddSeconds(1)));
    }

    [Fact]
    public void RestartAndCancelClearPausedState()
    {
        var timer = new Countdown(new AppSettings());
        timer.Start(TimeSpan.FromMinutes(5), Start);
        timer.TogglePause(Start);
        Assert.False(timer.Start(TimeSpan.Zero, Start));
        Assert.False(timer.Start(TimeSpan.FromHours(25), Start));
        Assert.True(timer.Paused);
        Assert.True(timer.Start(TimeSpan.FromHours(24), Start));
        Assert.False(timer.Paused);
        timer.TogglePause(Start);
        timer.Cancel();
        Assert.False(timer.Active);
        Assert.False(timer.TogglePause(Start));
        Assert.False(timer.TryFinish(Start.AddDays(2)));
    }
}
