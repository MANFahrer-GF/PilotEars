using NAudio.Wave;

namespace PilotEars.Tests;

// Helpers to generate and analyse test signals.
internal static class Signal
{
    public static float Db(double linear) => (float)(20 * Math.Log10(Math.Max(linear, 1e-12)));
    public static float Lin(double db) => (float)Math.Pow(10, db / 20);

    public static double Rms(ReadOnlySpan<float> x)
    {
        double s = 0; foreach (var v in x) s += v * v;
        return Math.Sqrt(s / Math.Max(1, x.Length));
    }

    public static float Peak(ReadOnlySpan<float> x)
    {
        float p = 0; foreach (var v in x) p = Math.Max(p, Math.Abs(v));
        return p;
    }

    /// <summary>Frequency via linear-interpolated rising zero crossings.</summary>
    public static double Frequency(ReadOnlySpan<float> x, int sampleRate)
    {
        double first = -1, last = -1; int count = 0;
        for (int i = 1; i < x.Length; i++)
        {
            if (x[i - 1] < 0 && x[i] >= 0)
            {
                double t = i - 1 + (-x[i - 1]) / (x[i] - x[i - 1]);
                if (first < 0) first = t; else count++;
                last = t;
            }
        }
        return count == 0 ? 0 : (double)count * sampleRate / (last - first);
    }

    /// <summary>
    /// SNR of a pure sine: least-squares fit of a·sin + b·cos at the known
    /// frequency, residual = noise + distortion.
    /// </summary>
    public static double SineSnrDb(ReadOnlySpan<float> x, double freq, int sampleRate)
    {
        double ss = 0, cc = 0, sc = 0, xs = 0, xc = 0;
        for (int i = 0; i < x.Length; i++)
        {
            double w = 2 * Math.PI * freq * i / sampleRate;
            double s = Math.Sin(w), c = Math.Cos(w);
            ss += s * s; cc += c * c; sc += s * c; xs += x[i] * s; xc += x[i] * c;
        }
        double det = ss * cc - sc * sc;
        double a = (xs * cc - xc * sc) / det, b = (xc * ss - xs * sc) / det;
        double sig = 0, res = 0;
        for (int i = 0; i < x.Length; i++)
        {
            double w = 2 * Math.PI * freq * i / sampleRate;
            double fit = a * Math.Sin(w) + b * Math.Cos(w);
            sig += fit * fit; res += (x[i] - fit) * (x[i] - fit);
        }
        return 10 * Math.Log10(sig / Math.Max(res, 1e-30));
    }

    /// <summary>Longest run of |x| below threshold (dropout detector), in samples.</summary>
    public static int LongestSilentRun(ReadOnlySpan<float> x, float threshold = 1e-4f)
    {
        int best = 0, cur = 0;
        foreach (var v in x)
        {
            if (Math.Abs(v) < threshold) { cur++; best = Math.Max(best, cur); }
            else cur = 0;
        }
        return best;
    }

    public static float[] Sine(int frames, int channels, int sampleRate, double freq, float amp, double phase = 0)
    {
        var buf = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            float v = amp * (float)Math.Sin(phase + 2 * Math.PI * freq * i / sampleRate);
            for (int c = 0; c < channels; c++) buf[i * channels + c] = v;
        }
        return buf;
    }

    /// <summary>Reads a provider fully into an array of the given number of samples.</summary>
    public static float[] Pull(ISampleProvider p, int samples, int block = 480)
    {
        var all = new float[samples];
        int pos = 0;
        var tmp = new float[block * p.WaveFormat.Channels];
        while (pos < samples)
        {
            int want = Math.Min(tmp.Length, samples - pos);
            int got = p.Read(tmp.AsSpan(0, want));
            if (got == 0) break;
            tmp.AsSpan(0, got).CopyTo(all.AsSpan(pos));
            pos += got;
        }
        return all;
    }

    public static float[] Channel(float[] interleaved, int channels, int ch)
    {
        var r = new float[interleaved.Length / channels];
        for (int i = 0; i < r.Length; i++) r[i] = interleaved[i * channels + ch];
        return r;
    }
}

/// <summary>Plays back a fixed buffer (or a generator function), then silence.</summary>
internal sealed class ArraySource : ISampleProvider
{
    private readonly float[] _data;
    private int _pos;
    public WaveFormat WaveFormat { get; }
    public ArraySource(float[] data, int sampleRate, int channels)
    {
        _data = data;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
    }
    public int Read(Span<float> buffer)
    {
        int n = Math.Min(buffer.Length, _data.Length - _pos);
        _data.AsSpan(_pos, Math.Max(0, n)).CopyTo(buffer);
        if (n < buffer.Length) buffer.Slice(Math.Max(0, n)).Clear();
        _pos += Math.Max(0, n);
        return buffer.Length;
    }
}

internal sealed class FuncSource : ISampleProvider
{
    private readonly Func<long, int, float> _f;   // (frame, channel) → sample
    private long _frame;
    public WaveFormat WaveFormat { get; }
    public FuncSource(int sampleRate, int channels, Func<long, int, float> f)
    {
        _f = f;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
    }
    public int Read(Span<float> buffer)
    {
        int ch = WaveFormat.Channels;
        for (int i = 0; i < buffer.Length / ch; i++, _frame++)
            for (int c = 0; c < ch; c++) buffer[i * ch + c] = _f(_frame, c);
        return buffer.Length;
    }
}
