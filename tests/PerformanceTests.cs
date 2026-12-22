using NAudio.Dsp;
using Xunit;

namespace DynIsland.Tests;

public class PerformanceTests
{
    [Fact]
    public void HiddenClockSleepsUntilDeadlineAndStopsWhenPaused()
    {
        var now = DateTime.UnixEpoch;
        var timer = new Countdown(new AppSettings());
        Assert.Null(timer.NextTick(now, false, false));
        Assert.Null(timer.NextTick(now, false, true));
        Assert.Equal(TimeSpan.FromSeconds(1), timer.NextTick(now, true, false));
        timer.Start(TimeSpan.FromHours(1), now);
        Assert.Equal(TimeSpan.FromHours(1), timer.NextTick(now, false, false));
        Assert.Equal(TimeSpan.FromSeconds(1), timer.NextTick(now, false, true));
        timer.TogglePause(now.AddSeconds(10));
        Assert.Null(timer.NextTick(now.AddDays(1), false, true));
        timer.TogglePause(now.AddDays(1));
        var end = now.AddDays(1).AddHours(1).AddSeconds(-10);
        Assert.Equal(TimeSpan.FromMilliseconds(50), timer.NextTick(end.AddMilliseconds(-50), true, false));
        Assert.True(timer.TryFinish(end.AddMinutes(1)));
        Assert.Null(timer.NextTick(end, false, false));
    }

    [Fact]
    public void FocusDeadlineReschedulesForBreakWithoutOneSecondTicks()
    {
        var now = DateTime.UnixEpoch;
        var timer = new Countdown(new AppSettings());
        timer.StartFocus(now);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.NextTick(now, false, false));
        now = now.AddMinutes(25);
        Assert.True(timer.AdvanceFocus(now));
        Assert.Equal(TimeSpan.FromMinutes(5), timer.NextTick(now, false, false));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    public void PackedSpectrumMatchesFullTransform(int rate)
    {
        int[] edges = [40, 120, 250, 500, 1000, 2000, 4000, 8000, 16000];
        var random = new Random(42);
        var input = new Complex[1024];
        var bands = new Spectrum();
        var output = new float[8];
        for (int block = 0; block < 16; block++)
        {
            for (int i = 0; i < input.Length; i++)
            {
                float sample = random.NextSingle() - 0.5f;
                bands.Add(sample, rate);
                input[i] = new Complex { X = sample * (float)FastFourierTransform.HammingWindow(i, input.Length) };
            }
            FastFourierTransform.FFT(true, 10, input);
            bands.Read(output);
            for (int band = 0; band < output.Length; band++)
            {
                float peak = 0;
                for (int k = Math.Max(1, edges[band] * 1024 / rate); k < edges[band + 1] * 1024 / rate; k++)
                {
                    var bin = input[k];
                    peak = Math.Max(peak, bin.X * bin.X + bin.Y * bin.Y);
                }
                float expected = Math.Clamp((MathF.Log10(peak + 1e-9f) + 7) / 6, 0, 1);
                Assert.InRange(Math.Abs(expected - output[band]), 0, 0.001f);
            }
        }
    }

    [Fact]
    public void NewAudioStreamDiscardsPartialBlockAndOldPeaks()
    {
        var spectrum = new Spectrum();
        for (int i = 0; i < 1536; i++) spectrum.Add((float)Math.Sin(i), 48000);
        spectrum.Reset();
        for (int i = 0; i < 1024; i++) spectrum.Add(0, 44100);
        var levels = new float[8];
        spectrum.Read(levels);
        Assert.All(levels, level => Assert.Equal(0, level));
    }

    [Fact]
    public void LyricsPreserveMultipleStampsAndMixedLineEndings()
    {
        var song = new TimedLyrics("[ar:Example]\r\n[0:01.5][0:03:250]  A  \r\n[0:02.04] B\n[00:05]\n[0:99]ignored");
        Assert.Equal("", song.At(TimeSpan.FromMilliseconds(1499)));
        Assert.Equal("A", song.At(TimeSpan.FromMilliseconds(1500)));
        Assert.Equal("B", song.At(TimeSpan.FromMilliseconds(2040)));
        Assert.Equal("A", song.At(TimeSpan.FromMilliseconds(3250)));
        Assert.Equal("", song.At(TimeSpan.FromSeconds(6)));
    }
}
