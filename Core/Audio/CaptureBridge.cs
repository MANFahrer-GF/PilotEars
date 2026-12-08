using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace PilotEars.Audio;

// Bridges the loopback CAPTURE device to the PLAYBACK device.
//
// Two different sound devices run on two different crystal clocks and often at
// two different sample rates (e.g. 48 kHz source, 44.1 kHz headset). A plain
// FIFO between them slowly fills up (latency creeps up, then audio is dropped)
// or runs dry (crackles). This class solves all of that in one place:
//
//   capture thread ─Write()─▶ lock-free mono ring buffer ─Read()─▶ playback thread
//                                                         │
//                                  cubic (Hermite) resampler with a tiny,
//                                  continuously adjusted ratio that keeps the
//                                  ring at its target fill level (= stable,
//                                  low latency forever, no drift)
//
// Also:
//  • Decodes float32 / PCM16 / PCM24 / PCM32 (incl. WAVE_FORMAT_EXTENSIBLE)
//    and downmixes any channel count to mono (radio is mono anyway).
//  • Honours the WASAPI "silent" flag (buffer contents are undefined then).
//  • Primes before playing (jitter buffer) and fades in after a dropout, so a
//    transmission starting never clicks.
//
// Single-producer / single-consumer: exactly one thread calls Write, exactly
// one thread calls Read. No locks on the audio path.
public sealed class CaptureBridge : ISampleProvider
{
    private enum SampleKind { Float32, Pcm16, Pcm24, Pcm32 }

    private readonly SampleKind _kind;
    private readonly int _inChannels;
    private readonly int _bytesPerFrame;
    private readonly int _inRate;

    private readonly float[] _ring;
    private readonly int _mask;
    private long _writePos;          // written by producer (Volatile)
    private long _readIndex;         // written by consumer (Volatile)
    private double _frac;            // consumer-only

    private readonly double _baseStep;   // inRate / outRate
    private readonly int _targetFill;    // samples (input rate)
    private readonly int _resyncFill;    // samples — beyond this we jump
    private double _fillAvg;             // smoothed fill (samples)
    private double _integral;            // PI controller state (learned drift)

    // Capture arrives in packets (~10 ms). Measured right before a packet the
    // ring looks emptier than right after one — a sawtooth that beats against
    // the playback period and fools the drift controller. So every packet is
    // time-stamped and the consumer extrapolates the "virtual" fill between
    // packets: samples already recorded by the device but not yet delivered.
    private sealed record WriteStamp(long Pos, double Time);
    private volatile WriteStamp _stamp = new(0, 0);
    private readonly Func<double> _clock;
    private bool _running;               // false = priming / silent
    private int _fadePos;
    private readonly int _fadeLen;

    // diagnostics (read from any thread)
    private long _underruns, _overflowDrops, _resyncs;
    private double _lastCorrection;
    public long Underruns => Interlocked.Read(ref _underruns);
    public long OverflowDrops => Interlocked.Read(ref _overflowDrops);
    public long Resyncs => Interlocked.Read(ref _resyncs);
    /// <summary>Current clock-drift correction in parts-per-million.</summary>
    public double DriftCorrectionPpm => Volatile.Read(ref _lastCorrection) * 1e6;
    /// <summary>Samples currently buffered, in milliseconds.</summary>
    public double BufferedMs => (Volatile.Read(ref _writePos) - Volatile.Read(ref _readIndex)) * 1000.0 / _inRate;
    public double TargetMs => _targetFill * 1000.0 / _inRate;
    /// <summary>Smoothed fill as seen by the drift controller, in milliseconds.</summary>
    public double AverageBufferedMs => _fillAvg * 1000.0 / _inRate;
    public bool IsPlaying => Volatile.Read(ref _running);

    private double _maxInputGapMs;
    /// <summary>Longest pause between two capture packets since the last call, in ms.
    /// Normal is about one device period (10 ms); far more means the SOURCE stalled.</summary>
    public double TakeMaxInputGapMs() => Interlocked.Exchange(ref _maxInputGapMs, 0);

    public WaveFormat WaveFormat { get; }

    /// <param name="clock">Seconds, monotonic. Injectable so tests can simulate device clocks.</param>
    public CaptureBridge(WaveFormat inputFormat, int outputSampleRate, double targetLatencyMs,
                         Func<double>? clock = null)
    {
        if (clock is null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            clock = () => sw.Elapsed.TotalSeconds;
        }
        _clock = clock;
        _kind = DetectKind(inputFormat);
        _inChannels = inputFormat.Channels;
        _bytesPerFrame = inputFormat.BlockAlign;
        _inRate = inputFormat.SampleRate;

        // ≥ 1.3 s of mono audio, power of two for cheap wrap-around.
        int cap = 1;
        while (cap < _inRate * 4 / 3) cap <<= 1;
        _ring = new float[cap];
        _mask = cap - 1;

        _baseStep = (double)_inRate / outputSampleRate;
        _targetFill = Math.Max(16, (int)(_inRate * targetLatencyMs / 1000.0));
        _resyncFill = Math.Min(cap - 64, _targetFill * 4 + _inRate / 10);
        _fillAvg = _targetFill;
        _fadeLen = Math.Max(1, outputSampleRate / 200); // 5 ms

        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(outputSampleRate, 1);
    }

    private static SampleKind DetectKind(WaveFormat f)
    {
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat;
        if (f.Encoding == WaveFormatEncoding.Extensible && f is WaveFormatExtensible ext)
            isFloat = ext.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT;

        int bytes = f.BlockAlign / Math.Max(1, f.Channels);
        if (isFloat && bytes == 4) return SampleKind.Float32;
        return bytes switch
        {
            2 => SampleKind.Pcm16,
            3 => SampleKind.Pcm24,
            4 => SampleKind.Pcm32,
            _ => throw new NotSupportedException($"Unsupported capture format: {f}"),
        };
    }

    // ── Producer (capture thread) ───────────────────────────────────────

    public void Write(ReadOnlySpan<byte> data, bool silent = false)
    {
        int frames = data.Length / _bytesPerFrame;
        if (frames <= 0) return;

        long w = _writePos;
        long r = Volatile.Read(ref _readIndex);
        long free = _ring.Length - 8 - (w - r);
        if (frames > free)
        {
            // Consumer stalled (e.g. output device gone). Drop the excess —
            // the consumer resyncs itself when it comes back.
            Interlocked.Add(ref _overflowDrops, frames - Math.Max(0, free));
            frames = (int)Math.Max(0, free);
            if (frames == 0) return;
        }

        if (silent)
        {
            for (int i = 0; i < frames; i++) _ring[(w + i) & _mask] = 0f;
        }
        else
        {
            float inv = 1f / _inChannels;
            for (int i = 0; i < frames; i++)
            {
                var frame = data.Slice(i * _bytesPerFrame, _bytesPerFrame);
                float sum = 0f;
                for (int c = 0; c < _inChannels; c++) sum += DecodeSample(frame, c);
                _ring[(w + i) & _mask] = sum * inv;
            }
        }
        Volatile.Write(ref _writePos, w + frames);
        double now = _clock();
        double gapMs = (now - _stamp.Time) * 1000.0;
        if (_stamp.Time > 0 && gapMs > _maxInputGapMs) _maxInputGapMs = gapMs;
        _stamp = new WriteStamp(w + frames, now);
    }

    private float DecodeSample(ReadOnlySpan<byte> frame, int channel)
    {
        switch (_kind)
        {
            case SampleKind.Float32:
                return BinaryPrimitives.ReadSingleLittleEndian(frame.Slice(channel * 4, 4));
            case SampleKind.Pcm16:
                return BinaryPrimitives.ReadInt16LittleEndian(frame.Slice(channel * 2, 2)) / 32768f;
            case SampleKind.Pcm24:
            {
                var s = frame.Slice(channel * 3, 3);
                int v = (s[0] << 8) | (s[1] << 16) | (s[2] << 24); // sign-extend via top byte
                return (v >> 8) / 8388608f;
            }
            default:
                return BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(channel * 4, 4)) / 2147483648f;
        }
    }

    // ── Consumer (playback thread) ──────────────────────────────────────

    public int Read(Span<float> buffer)
    {
        long w = Volatile.Read(ref _writePos);
        long idx = _readIndex;
        long avail = w - idx;

        if (avail > _resyncFill)
        {
            // Way too much buffered (we were stalled): jump to the target so
            // latency snaps back instead of dragging along for seconds.
            idx = w - _targetFill;
            _frac = 0;
            _fillAvg = _targetFill;
            avail = _targetFill;
            Interlocked.Increment(ref _resyncs);
        }

        if (!_running)
        {
            if (avail >= _targetFill + 4)
            {
                // start exactly AT the target fill (skip any surplus), so the
                // drift controller has no start-up transient to work off
                // (target refers to the VIRTUAL fill, see WriteStamp)
                var st0 = _stamp;
                double since0 = Math.Clamp(_clock() - st0.Time, 0.0, 0.05);
                long start = (long)Math.Round(st0.Pos + since0 * _inRate) - _targetFill;
                idx = Math.Min(start, w - 4);
                avail = w - idx;
                _frac = 0;
                _running = true;
                _fadePos = 0;
                _fillAvg = _targetFill;
            }
            else
            {
                buffer.Clear();
                Volatile.Write(ref _readIndex, idx);
                return buffer.Length;
            }
        }

        // Drift control: PI controller on the smoothed fill error.
        //  • The I-term learns the steady clock offset between the two devices
        //    (real crystals: well within ±100 ppm) and holds it.
        //  • The P-term is deliberately gentle: capture arrives in ~10 ms
        //    packets, so the measured fill jumps by a packet every now and then
        //    even though the true fill barely moved. A strong P-term would turn
        //    each jump into an audible pitch wobble.
        // Total correction is capped at ±0.5 % (far below audibility for speech).
        double blockSec = buffer.Length / (double)WaveFormat.SampleRate;
        var stamp = _stamp;
        double sincePacket = Math.Clamp(_clock() - stamp.Time, 0.0, 0.05);
        double virtualFill = stamp.Pos + sincePacket * _inRate - idx;
        double alpha = Math.Min(1.0, blockSec / 1.0);           // ~1 s smoothing
        _fillAvg += (virtualFill - _fillAvg) * alpha;
        double err = (_fillAvg - _targetFill) / _targetFill;
        const double kp = 0.01, ki = kp / 30.0;                 // 30 s integral time (well damped)
        _integral = Math.Clamp(_integral + err * ki * blockSec, -0.005, 0.005);
        double corr = Math.Clamp(kp * err + _integral, -0.005, 0.005);
        Volatile.Write(ref _lastCorrection, corr);
        double step = _baseStep * (1.0 + corr);

        var ring = _ring;
        int mask = _mask;
        double frac = _frac;
        int n = 0;
        for (; n < buffer.Length; n++)
        {
            if (idx + 3 > w)
            {
                // Underrun: source stopped delivering (end of transmission or
                // device hiccup). Go silent and re-prime.
                _running = false;
                Interlocked.Increment(ref _underruns);
                break;
            }

            float y0 = ring[(idx - 1) & mask];
            float y1 = ring[idx & mask];
            float y2 = ring[(idx + 1) & mask];
            float y3 = ring[(idx + 2) & mask];
            float s = Hermite(y0, y1, y2, y3, (float)frac);

            if (_fadePos < _fadeLen)
            {
                s *= _fadePos / (float)_fadeLen;
                _fadePos++;
            }
            buffer[n] = s;

            frac += step;
            int adv = (int)frac;
            idx += adv;
            frac -= adv;
        }
        if (n < buffer.Length) buffer.Slice(n).Clear();

        _frac = frac;
        Volatile.Write(ref _readIndex, idx);
        return buffer.Length;
    }

    // 4-point, 3rd-order Hermite (Catmull-Rom) interpolation.
    private static float Hermite(float y0, float y1, float y2, float y3, float t)
    {
        float c1 = 0.5f * (y2 - y0);
        float c2 = y0 - 2.5f * y1 + 2f * y2 - 0.5f * y3;
        float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
        return ((c3 * t + c2) * t + c1) * t + y1;
    }

    /// <summary>Convenience for tests: write interleaved float32 frames.</summary>
    public void WriteFloat(ReadOnlySpan<float> interleaved, bool silent = false)
        => Write(MemoryMarshal.AsBytes(interleaved), silent);
}
