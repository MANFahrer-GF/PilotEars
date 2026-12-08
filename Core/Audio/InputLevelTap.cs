using NAudio.Wave;

namespace PilotEars.Audio;

// Pass-through provider that measures the signal.
//  - TakePeak():       highest peak since the last call (UI meters — never
//                      misses a transient between two 30 fps frames)
//  - CurrentPeak:      peak of the most recent buffer
//  - CurrentEnvelope:  instant-attack / 150 ms-release envelope (drives the
//                      Discord duck trigger — bridges gaps between syllables)
public sealed class InputLevelTap : ISampleProvider
{
    private readonly ISampleProvider _source;
    private volatile float _currentPeak;
    private volatile float _currentEnvelope;
    private int _peakHoldBits;   // float bits, swapped atomically

    private float _env;
    private readonly float _releaseCoef;

    public WaveFormat WaveFormat => _source.WaveFormat;
    public float CurrentPeak => _currentPeak;
    public float CurrentEnvelope => _currentEnvelope;

    /// <summary>Optional observer for every processed block (e.g. a scope view).</summary>
    public Action<float>? BlockPeak { get; set; }

    public InputLevelTap(ISampleProvider source, float releaseMs = 150f)
    {
        _source = source;
        _releaseCoef = MathF.Exp(-1f / (source.WaveFormat.SampleRate * source.WaveFormat.Channels * releaseMs / 1000f));
    }

    public float TakePeak() => BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref _peakHoldBits, 0));

    public int Read(Span<float> buffer)
    {
        int read = _source.Read(buffer);
        float peak = 0f;
        float env = _env;
        for (int i = 0; i < read; i++)
        {
            float a = MathF.Abs(buffer[i]);
            if (a > peak) peak = a;
            env = a > env ? a : env * _releaseCoef;
        }
        _env = env;
        _currentPeak = peak;
        _currentEnvelope = env;

        // max-hold until the UI takes it
        int newBits = BitConverter.SingleToInt32Bits(peak);
        int old;
        do
        {
            old = Volatile.Read(ref _peakHoldBits);
            if (BitConverter.Int32BitsToSingle(old) >= peak) break;
        } while (Interlocked.CompareExchange(ref _peakHoldBits, newBits, old) != old);

        BlockPeak?.Invoke(peak);
        return read;
    }
}
