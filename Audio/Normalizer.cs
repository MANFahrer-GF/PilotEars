using NAudio.Wave;

namespace PilotEars.Audio;

// AGC / loudness leveler.
//
// Tracks RMS with a 1-pole envelope and steers a smoothed gain so the RMS sits
// at TargetDb. Below the gate (silence between transmissions) the gain is
// frozen so noise isn't pumped up.
//
// Two protections against the classic "quiet pilot, then loud pilot = ears
// blown" problem (the gain is still high from the quiet one when the loud one
// keys up):
//   1. Silence decay — after SilenceHoldMs of gate-closed silence, a gain above
//      RestGainDb eases back down to RestGainDb. Reductions (loud pilots) are
//      kept, so a quiet follow-up is merely quiet for a moment, never painful.
//   2. Fast attack — if the signal is more than 6 dB too loud, the gain comes
//      down with FastAttackMs instead of the normal attack.
public sealed class Normalizer : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;

    private float _rmsEnvSq;
    private float _fastEnvSq;        // 5 ms detector — only for overload onsets
    private float _currentGain = 1f;
    private int _silentSamples;

    private readonly float _rmsCoef, _fastRmsCoef, _attackCoef, _fastAttackCoef, _releaseCoef, _silenceCoef;
    private const float OverloadHeadroom = 2f;   // +6 dB over target triggers the fast path
    private readonly bool _onsetGuard;
    private readonly int _silenceHoldSamples;

    private volatile float _targetLinear;
    private volatile float _maxGainLinear;
    private volatile float _gateLinear;
    private volatile float _restGainLinear;

    public WaveFormat WaveFormat => _source.WaveFormat;
    public float CurrentGainDb => 20f * MathF.Log10(MathF.Max(_currentGain, 1e-6f));
    public bool Bypass { get; set; }

    public float TargetDb { set => _targetLinear = DbToLin(value); }
    public float MaxGainDb { set => _maxGainLinear = DbToLin(value); }
    public float GateDb { set => _gateLinear = DbToLin(value); }
    public float RestGainDb { set => _restGainLinear = DbToLin(value); }

    public Normalizer(ISampleProvider source,
                      float targetDb = -18f,
                      float maxGainDb = 24f,
                      float gateDb = -55f,
                      float attackMs = 80f,
                      float releaseMs = 600f,
                      float rmsWindowMs = 50f,
                      float fastAttackMs = 8f,
                      float silenceHoldMs = 400f,
                      float silenceDecayMs = 350f,
                      float restGainDb = 6f,
                      bool onsetGuard = true)
    {
        _onsetGuard = onsetGuard;
        _source = source;
        _channels = source.WaveFormat.Channels;
        _sampleRate = source.WaveFormat.SampleRate;
        TargetDb = targetDb;
        MaxGainDb = maxGainDb;
        GateDb = gateDb;
        RestGainDb = restGainDb;
        _attackCoef = TimeToCoef(attackMs);
        _fastAttackCoef = TimeToCoef(fastAttackMs);
        _releaseCoef = TimeToCoef(releaseMs);
        _silenceCoef = TimeToCoef(silenceDecayMs);
        _rmsCoef = TimeToCoef(rmsWindowMs);
        _fastRmsCoef = TimeToCoef(5f);
        _silenceHoldSamples = (int)(_sampleRate * silenceHoldMs / 1000f);
    }

    public int Read(Span<float> buffer)
    {
        int read = _source.Read(buffer);
        if (Bypass) return read;
        int frames = read / _channels;

        float target = _targetLinear;
        float maxGain = _maxGainLinear;
        float gateSq = _gateLinear * _gateLinear;
        float restGain = _restGainLinear;
        float invCh = 1f / _channels;

        float rmsEnvSq = _rmsEnvSq;
        float fastEnvSq = _fastEnvSq;
        float gain = _currentGain;
        int silent = _silentSamples;

        for (int f = 0; f < frames; f++)
        {
            int idx = f * _channels;
            float sumSq = 0f;
            for (int c = 0; c < _channels; c++)
            {
                float s = buffer[idx + c];
                sumSq += s * s;
            }
            float meanSq = sumSq * invCh;
            rmsEnvSq += (meanSq - rmsEnvSq) * _rmsCoef;
            fastEnvSq += (meanSq - fastEnvSq) * _fastRmsCoef;

            float desired, coef;
            if (rmsEnvSq < gateSq)
            {
                silent++;
                if (silent > _silenceHoldSamples && gain > restGain)
                {
                    desired = restGain;
                    coef = _silenceCoef;
                }
                else
                {
                    desired = gain;   // freeze — no boost during silence
                    coef = 0f;
                }
            }
            else
            {
                silent = 0;
                float rms = MathF.Sqrt(rmsEnvSq);
                desired = target / rms;
                if (desired > maxGain) desired = maxGain;

                // Onset guard: the 50 ms RMS is too slow to catch a screamer keying
                // up. If the fast detector says we'd be more than +6 dB over the
                // target, cap the gain right now (fast attack follows below).
                float fastRms = MathF.Sqrt(fastEnvSq);
                if (_onsetGuard && fastRms * gain > target * OverloadHeadroom)
                {
                    float cap = target * OverloadHeadroom / fastRms;
                    if (cap < desired) desired = cap;
                }
                if (desired < 0.01f) desired = 0.01f;

                if (desired < gain)
                    coef = desired < gain * 0.5f ? _fastAttackCoef : _attackCoef;
                else
                    coef = _releaseCoef;
            }

            gain += (desired - gain) * coef;

            for (int c = 0; c < _channels; c++)
                buffer[idx + c] *= gain;
        }

        _rmsEnvSq = rmsEnvSq;
        _fastEnvSq = fastEnvSq;
        _currentGain = gain;
        _silentSamples = silent;
        return read;
    }

    private float TimeToCoef(float ms)
    {
        if (ms <= 0f) return 1f;
        return 1f - MathF.Exp(-1f / (_sampleRate * ms / 1000f));
    }

    private static float DbToLin(float db) => MathF.Pow(10f, db / 20f);
}
