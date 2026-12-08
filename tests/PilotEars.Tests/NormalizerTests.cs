using PilotEars.Audio;
using Xunit;

namespace PilotEars.Tests;

public class NormalizerTests
{
    private const int Rate = 48000;

    // Speech-like test signal: 300 Hz + 1.1 kHz with a 4 Hz syllable envelope.
    private static float Speech(long n, float amp)
    {
        double t = n / (double)Rate;
        double env = 0.6 + 0.4 * Math.Sin(2 * Math.PI * 4 * t);
        return (float)(amp * env * (0.7 * Math.Sin(2 * Math.PI * 300 * t) + 0.3 * Math.Sin(2 * Math.PI * 1100 * t)));
    }

    // Calibrated: amplitude for a given RMS level of the Speech() signal.
    private static readonly double UnitRms = Math.Sqrt(Enumerable.Range(0, Rate).Average(n => Math.Pow(Speech(n, 1f), 2)));
    private static float Amp(float rmsDb) => (float)(Signal.Lin(rmsDb) / UnitRms);

    [Theory]
    [InlineData(-40f)]   // whisperer (needs +22 dB of the 24 dB max)
    [InlineData(-30f)]
    [InlineData(-8f)]    // screamer
    public void Converges_to_target_loudness(float inputDb)
    {
        float amp = Amp(inputDb);
        var norm = new Normalizer(new FuncSource(Rate, 1, (n, _) => Speech(n, amp)), targetDb: -18f);
        var outp = Signal.Pull(norm, Rate * 4);
        var tail = outp.AsSpan(Rate * 3);   // last second
        double rmsDb = Signal.Db(Signal.Rms(tail));
        Assert.InRange(rmsDb, -20.0, -16.0);
    }

    [Fact]
    public void Silence_does_not_pump_up_the_noise_floor()
    {
        // speech, then -70 dB hiss
        var rnd = new Random(3);
        float speechAmp = Amp(-30);
        var src = new FuncSource(Rate, 1, (n, _) =>
            n < Rate * 3 ? Speech(n, speechAmp) : (float)((rnd.NextDouble() * 2 - 1) * Signal.Lin(-70)));
        var norm = new Normalizer(src, targetDb: -18f, restGainDb: 6f);
        Signal.Pull(norm, Rate * 3);
        float gainAfterSpeech = norm.CurrentGainDb;
        Signal.Pull(norm, Rate * 3);
        // never boosted above the speech gain while silent (it may only come down to the rest level)
        Assert.True(norm.CurrentGainDb <= gainAfterSpeech + 0.01f);
    }

    [Fact]
    public void Loud_pilot_after_quiet_pilot_is_not_a_blast()
    {
        // quiet pilot (-42 dB) for 3 s → 1.5 s pause → screamer (-6 dB)
        float quiet = Amp(-42), loud = Amp(-6);
        var src = new FuncSource(Rate, 1, (n, _) =>
            n < Rate * 3 ? Speech(n, quiet) :
            n < Rate * 9 / 2 ? 0f :
            Speech(n, loud));
        // What the user hears: normalizer → limiter (VATSIM preset: -3 dB ceiling, 150 ms look-ahead)
        var norm = new Normalizer(src, targetDb: -18f);
        var chain = new BrickWallLimiter(norm, ceilingDb: -3f, lookaheadMs: 150f, releaseMs: 200f);
        var outp = Signal.Pull(chain, Rate * 6);
        int la = Rate * 150 / 1000;                 // limiter delay
        int onset = Rate * 9 / 2 + la;

        // 1. never louder than the ceiling, not even for a sample
        Assert.True(Signal.Peak(outp) <= Signal.Lin(-3) + 1e-6f);
        // 2. from 30 ms after key-up the level is back within +8 dB of the target
        double after30 = Signal.Db(Signal.Rms(outp.AsSpan(onset + Rate * 30 / 1000, Rate / 10)));
        Assert.True(after30 < -18 + 8, $"30–130 ms after onset: {after30:F1} dBFS");

        // 3. clearly tamer than the old behaviour (no silence decay, no onset
        //    guard, normal attack) over the first 300 ms
        var naiveNorm = new Normalizer(new FuncSource(Rate, 1, (n, _) =>
            n < Rate * 3 ? Speech(n, quiet) : n < Rate * 9 / 2 ? 0f : Speech(n, loud)),
            targetDb: -18f, fastAttackMs: 80f, silenceHoldMs: 1e9f, onsetGuard: false);
        var naive = Signal.Pull(new BrickWallLimiter(naiveNorm, -3f, 150f, 200f), Rate * 6);
        double newDb = Signal.Db(Signal.Rms(outp.AsSpan(onset, Rate * 3 / 10)));
        double oldDb = Signal.Db(Signal.Rms(naive.AsSpan(onset, Rate * 3 / 10)));
        Assert.True(newDb < oldDb - 4, $"first 300 ms: new {newDb:F1} dBFS vs old {oldDb:F1} dBFS");
    }

    [Fact]
    public void Bypass_is_transparent()
    {
        var data = Signal.Sine(Rate, 1, Rate, 500, 0.01f);
        var norm = new Normalizer(new ArraySource(data, Rate, 1)) { Bypass = true };
        var outp = Signal.Pull(norm, Rate);
        Assert.Equal(data, outp);
    }
}
