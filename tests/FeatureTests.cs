using Xunit;

namespace DynIsland.Tests;

public class FeatureTests
{
    [Fact]
    public void FocusRunsFourWorkPeriodsAndThreeBreaks()
    {
        var settings = new AppSettings { WorkMinutes = 15, BreakMinutes = 3 };
        var timer = new Countdown(settings);
        var now = DateTime.UnixEpoch;
        timer.StartFocus(now);
        for (int round = 1; round <= 4; round++)
        {
            Assert.Equal($"Focus {round}/4", timer.Phase);
            Assert.False(timer.AdvanceFocus(now.AddMinutes(14)));
            now = now.AddMinutes(15);
            if (round == 4) break;
            Assert.True(timer.AdvanceFocus(now));
            Assert.Equal($"Break {round}/4", timer.Phase);
            Assert.Equal(TimeSpan.FromMinutes(3), timer.Remaining(now));
            now = now.AddMinutes(3);
            Assert.True(timer.AdvanceFocus(now));
        }
        Assert.False(timer.AdvanceFocus(now));
        Assert.True(timer.TryFinish(now));
        Assert.Equal("", timer.Phase);
        Assert.False(timer.Active);
    }

    [Fact]
    public void FocusPausesAndCanBeReplacedByOrdinaryTimer()
    {
        var timer = new Countdown(new AppSettings());
        var now = DateTime.UnixEpoch;
        timer.StartFocus(now);
        timer.TogglePause(now.AddMinutes(1));
        Assert.False(timer.AdvanceFocus(now.AddHours(1)));
        Assert.Equal(TimeSpan.FromMinutes(24), timer.Remaining(now.AddHours(1)));
        timer.Start(TimeSpan.FromSeconds(60), now);
        Assert.Equal("", timer.Phase);
        Assert.False(timer.AdvanceFocus(now.AddMinutes(1)));
        Assert.True(timer.TryFinish(now.AddMinutes(1)));
    }

    [Fact]
    public void LyricsSupportRepeatedLinesAndBackwardSeeks()
    {
        var lyrics = new TimedLyrics("[ar:Example]\n[00:01.23][01:00.5]Echo\n[00:02.001]Second\n[00:05]\n");
        Assert.Equal("", lyrics.At(TimeSpan.FromMilliseconds(1229)));
        Assert.Equal("Echo", lyrics.At(TimeSpan.FromMilliseconds(1230)));
        Assert.Equal("Second", lyrics.At(TimeSpan.FromMilliseconds(2001)));
        Assert.Equal("", lyrics.At(TimeSpan.FromSeconds(9)));
        Assert.Equal("Echo", lyrics.At(TimeSpan.FromMilliseconds(60500)));
        Assert.Equal("Second", lyrics.At(TimeSpan.FromSeconds(3)));
        Assert.False(new TimedLyrics("Untimed lyrics").Available);
    }

    [Theory]
    [InlineData("v1.2", true)]
    [InlineData("1.1.0", false)]
    [InlineData("1.1.1", true)]
    [InlineData("v1.1.0.0", false)]
    [InlineData("v2.0.0-beta", false)]
    [InlineData("1.0.9", false)]
    public void UpdatesOnlyShowNewerStableVersions(string tag, bool newer)
    {
        Assert.Equal(newer, OnlineServices.IsNewer(tag, new Version(1, 1, 0, 0)));
    }

    [Theory]
    [InlineData(375, 2)]
    [InlineData(1500, 4)]
    [InlineData(6000, 6)]
    public void SpectrumLocatesToneAndReturnsToSilence(int frequency, int band)
    {
        var spectrum = new Spectrum();
        for (int i = 0; i < 1024; i++)
            spectrum.Add((float)Math.Sin(2 * Math.PI * i * frequency / 48000), 48000);
        var levels = new float[8];
        spectrum.Read(levels);
        Assert.True(levels[band] > 0.8);
        Assert.Equal(band, Array.IndexOf(levels, levels.Max()));
        spectrum.Read(levels);
        Assert.All(levels, peak => Assert.Equal(0f, peak));
    }
}
