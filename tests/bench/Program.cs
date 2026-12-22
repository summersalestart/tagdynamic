using System.Diagnostics;
using DynIsland;

var text = string.Join("\r\n", Enumerable.Range(0, 120)
    .Select(i => $"[{i / 30:00}:{i % 30 * 2:00}.30]Example line {i}"));
var signal = Enumerable.Range(0, 48000)
    .Select(i => (float)(Math.Sin(i * 0.382) * 0.3 + Math.Sin(i * 0.091) * 0.5)).ToArray();
var spectrum = new Spectrum();
var output = new float[8];

Measure("One second of 48 kHz audio", 150, () =>
{
    for (int i = 0; i < signal.Length; i++)
    {
        spectrum.Add(signal[i], 48000);
        if (i % 2400 == 2399) spectrum.Read(output);
    }
});
Measure("120 timed lyric lines", 600, () =>
{
    var lyrics = new TimedLyrics(text);
    if (lyrics.At(TimeSpan.FromSeconds(205)) != "Example line 102")
        throw new InvalidOperationException("Unexpected lyric");
});

static void Measure(string name, int count, Action run)
{
    for (int i = 0; i < 100; i++) run();
    var samples = new double[9];
    long bytes = 0;
    for (int i = 0; i < samples.Length; i++)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int j = 0; j < count; j++) run();
        samples[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / count;
        bytes += GC.GetAllocatedBytesForCurrentThread() - before;
    }
    Array.Sort(samples);
    Console.WriteLine($"{name}: median {samples[4]:F2} us, {bytes / (samples.Length * count)} B/op");
}
