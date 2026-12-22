using NAudio.Dsp;

namespace DynIsland;

// A single writer on the WASAPI thread and one consumer on the UI timer.
internal sealed class Spectrum
{
    private const int Size = 1024;
    private const int Half = Size / 2;
    private static readonly int[] Edges = [40, 120, 250, 500, 1000, 2000, 4000, 8000, 16000];
    private static readonly float[] Window = Enumerable.Range(0, Size)
        .Select(i => (float)FastFourierTransform.HammingWindow(i, Size)).ToArray();
    private static readonly Complex[] Rotation = Enumerable.Range(0, Half)
        .Select(k => new Complex { X = (float)Math.Cos(2 * Math.PI * k / Size), Y = (float)Math.Sin(2 * Math.PI * k / Size) }).ToArray();
    private readonly Complex[] samples = new Complex[Half];
    private readonly float[] peaks = new float[Edges.Length - 1];
    private int count;

    public void Reset()
    {
        count = 0;
        lock (peaks) Array.Clear(peaks);
    }

    public void Add(float sample, int rate)
    {
        int index = count++;
        float value = sample * Window[index];
        // Interleave the even and odd samples in a single half-size complex FFT.
        if ((index & 1) == 0) samples[index / 2].X = value;
        else samples[index / 2].Y = value;
        if (count == Size) Analyze(rate);
    }

    private void Analyze(int rate)
    {
        count = 0;
        FastFourierTransform.FFT(true, 9, samples);
        Span<float> levels = stackalloc float[8];
        int start = Math.Max(1, Edges[0] * Size / rate);
        for (int band = 0; band < levels.Length; band++)
        {
            int end = Math.Min(Half, Edges[band + 1] * Size / rate);
            float peak = 0;
            for (int k = start; k < end; k++)
            {
                // Recover only the positive-frequency bins used by the bars.
                // E = (Z[k] + conj(Z[Half-k])) / 2, O = (Z[k] - conj(Z[Half-k])) / 2i.
                // NAudio normalizes by Half. Divide E + exp(-iθ)O by another 2.
                var a = samples[k];
                var b = samples[Half - k];
                var w = Rotation[k];
                float oddX = a.Y + b.Y, oddY = b.X - a.X;
                float x = a.X + b.X + w.X * oddX + w.Y * oddY;
                float y = a.Y - b.Y + w.X * oddY - w.Y * oddX;
                peak = Math.Max(peak, x * x + y * y);
            }
            start = Math.Max(1, end);
            levels[band] = Math.Clamp((MathF.Log10(peak / 16 + 1e-9f) + 7) / 6, 0, 1);
        }
        lock (peaks)
            for (int i = 0; i < peaks.Length; i++) peaks[i] = Math.Max(peaks[i], levels[i]);
    }

    public void Read(Span<float> destination)
    {
        lock (peaks)
        {
            peaks.CopyTo(destination);
            Array.Clear(peaks);
        }
    }
}
