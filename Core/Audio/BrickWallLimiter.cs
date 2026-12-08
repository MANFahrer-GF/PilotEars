using NAudio.Wave;

namespace PilotEars.Audio;

// True-look-ahead brick-wall limiter.
//
// Per input frame the gain needed to keep that frame under the ceiling is
// computed. That gain curve is then
//   1. min-held over the look-ahead window   (so every sample in the window
//                                             sees the deepest dip coming),
//   2. release-smoothed upwards              (instant down, exponential up),
//   3. box-averaged over the same window     (turns the step into a straight
//                                             ramp that arrives EXACTLY when
//                                             the peak leaves the delay line).
// The audio is delayed by the look-ahead, so the gain is already down when a
// peak reaches the output — no overshoot, no clicks. Mathematically the output
// can't exceed the ceiling; a final hard clip only guards against float noise.
//
// Look-ahead 0 degenerates to an instant-attack limiter with zero latency.
//
// Bypass keeps the delay line running (gain = 1), so toggling A/B never shifts
// the audio in time.
public sealed class BrickWallLimiter : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;

    private volatile float _ceilingLin;
    private volatile float _releaseCoef;
    private float _releaseMs = 50f;
    private float _lastGain = 1f;
    private long _clipCount;

    // All look-ahead state lives in ONE object that the UI thread replaces
    // atomically; the audio thread snapshots it once per Read().
    private sealed class State
    {
        public readonly int Window;          // L + 1 frames (gain window)
        public readonly int Lookahead;       // L frames (audio delay)
        public readonly float[] Delay;       // L * channels
        public readonly float[] Box;         // ring of smoothed gains (box filter)
        // Monotonic deque for the sliding-window minimum: (absolute frame
        // position, target) pairs with increasing targets front → back.
        public readonly long[] DqPos;
        public readonly float[] DqVal;
        public int DqHead, DqCount;
        public long Pos;                     // frames processed
        public double BoxSum;
        public float Env = 1f;
        public int SinceRecalc;

        public State(int lookahead, int channels)
        {
            Window = lookahead + 1;
            Lookahead = lookahead;
            Delay = new float[Math.Max(1, lookahead) * channels];
            Box = new float[Window];
            DqPos = new long[Window];
            DqVal = new float[Window];
            Array.Fill(Box, 1f);
            BoxSum = Window;
        }
    }

    private volatile State _state;

    public WaveFormat WaveFormat => _source.WaveFormat;
    public bool Bypass { get; set; }
    public float CurrentReductionDb => 20f * MathF.Log10(MathF.Max(_lastGain, 1e-6f));
    public int LookaheadFrames => _state.Lookahead;
    /// <summary>Samples that hit the safety clip (should stay 0).</summary>
    public long ClipCount => Interlocked.Read(ref _clipCount);

    public float ReleaseMs
    {
        get => _releaseMs;
        set
        {
            _releaseMs = Math.Max(1f, value);
            _releaseCoef = 1f - MathF.Exp(-1f / (_sampleRate * _releaseMs / 1000f));
        }
    }

    public void SetCeilingDb(float db) => _ceilingLin = MathF.Pow(10f, db / 20f);

    public void SetLookaheadMs(float ms)
    {
        int frames = Math.Max(0, (int)(_sampleRate * ms / 1000f));
        if (_state is not null && frames == _state.Window - 1) return;
        _state = new State(frames, _channels);
    }

    public BrickWallLimiter(ISampleProvider source, float ceilingDb = -1f, float lookaheadMs = 5f, float releaseMs = 50f)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        _sampleRate = source.WaveFormat.SampleRate;
        SetCeilingDb(ceilingDb);
        ReleaseMs = releaseMs;
        _state = new State(Math.Max(0, (int)(_sampleRate * lookaheadMs / 1000f)), _channels);
    }

    public int Read(Span<float> buffer)
    {
        int read = _source.Read(buffer);
        int frames = read / _channels;
        var st = _state;
        int ch = _channels;
        int win = st.Window;
        float ceiling = _ceilingLin;
        float relCoef = _releaseCoef;
        bool bypass = Bypass;
        float gain = 1f;
        long clips = 0;

        for (int f = 0; f < frames; f++)
        {
            int bi = f * ch;
            int slot = (int)(st.Pos % win);

            // 1. raw target for the incoming frame
            float peak = 0f;
            for (int c = 0; c < ch; c++)
            {
                float a = MathF.Abs(buffer[bi + c]);
                if (a > peak) peak = a;
            }
            float target = peak > ceiling ? ceiling / peak : 1f;

            // 2. min-hold over the last `win` frames (monotonic deque, O(1) amortised)
            long pos = st.Pos;
            while (st.DqCount > 0 && st.DqPos[st.DqHead] <= pos - win)
            {
                st.DqHead = (st.DqHead + 1) % win;
                st.DqCount--;
            }
            while (st.DqCount > 0 && st.DqVal[(st.DqHead + st.DqCount - 1) % win] >= target)
                st.DqCount--;
            int back = (st.DqHead + st.DqCount) % win;
            st.DqPos[back] = pos;
            st.DqVal[back] = target;
            st.DqCount++;
            float held = st.DqVal[st.DqHead];

            // 3. release smoothing: instant down, exponential up
            float env = st.Env;
            env = held < env ? held : env + (held - env) * relCoef;
            st.Env = env;

            // 4. box filter over the window
            st.BoxSum += env - st.Box[slot];
            st.Box[slot] = env;
            if (++st.SinceRecalc >= 8192)
            {
                // kill accumulated floating-point drift in the running sum
                double s = 0; for (int i = 0; i < win; i++) s += st.Box[i];
                st.BoxSum = s; st.SinceRecalc = 0;
            }
            gain = (float)(st.BoxSum / win);

            // 5. swap the new frame into the L-frame delay line, emit the frame
            //    from L frames ago — whose peak is inside the gain window [n-L, n].
            int la = st.Lookahead;
            int di = la == 0 ? 0 : (int)(pos % la) * ch;
            for (int c = 0; c < ch; c++)
            {
                float delayed;
                if (la == 0) delayed = buffer[bi + c];
                else
                {
                    delayed = st.Delay[di + c];
                    st.Delay[di + c] = buffer[bi + c];
                }
                float s = bypass ? delayed : delayed * gain;
                if (!bypass)
                {
                    // When the gain is exactly what a peak needs, the result can land
                    // one float ulp above the ceiling — clamp that silently; only a
                    // real overshoot counts as a clip.
                    float a = MathF.Abs(s);
                    if (a > ceiling)
                    {
                        if (a > ceiling * 1.00001f) clips++;
                        s = s > 0 ? ceiling : -ceiling;
                    }
                }
                buffer[bi + c] = s;
            }
            st.Pos++;
        }

        _lastGain = bypass ? 1f : gain;
        if (clips > 0) Interlocked.Add(ref _clipCount, clips);
        return read;
    }
}
