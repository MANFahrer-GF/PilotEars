using PilotEars.Audio;
using Xunit;

namespace PilotEars.Tests;

public class LimiterTests
{
    private const int Rate = 48000;

    [Theory]
    [InlineData(0f)]
    [InlineData(5f)]
    [InlineData(50f)]
    [InlineData(150f)]
    public void Output_never_exceeds_ceiling_on_random_bursts(float lookaheadMs)
    {
        var rnd = new Random(42);
        // speech-ish noise with random screamer bursts up to +12 dBFS
        var src = new FuncSource(Rate, 2, (n, c) =>
        {
            double burst = (n / 2400) % 7 == 3 ? 4.0 : 0.3;
            return (float)((rnd.NextDouble() * 2 - 1) * burst);
        });
        var lim = new BrickWallLimiter(src, ceilingDb: -3f, lookaheadMs: lookaheadMs, releaseMs: 80f);
        var outp = Signal.Pull(lim, Rate * 2 * 5);

        float ceiling = Signal.Lin(-3);
        Assert.True(Signal.Peak(outp) <= ceiling + 1e-6f, $"peak {Signal.Peak(outp)} > {ceiling}");
        if (lookaheadMs > 0)
            Assert.Equal(0, lim.ClipCount);   // true look-ahead: the safety clip never fires
    }

    [Theory]
    [InlineData(5f)]
    [InlineData(20f)]
    [InlineData(150f)]
    public void Audio_is_delayed_by_exactly_the_lookahead(float lookaheadMs)
    {
        var data = new float[Rate];
        data[1000] = 0.1f;  // impulse below ceiling
        var lim = new BrickWallLimiter(new ArraySource(data, Rate, 1), -1f, lookaheadMs);
        var outp = Signal.Pull(lim, Rate);
        int expected = 1000 + (int)(Rate * lookaheadMs / 1000f);
        Assert.Equal(expected, Array.FindIndex(outp, v => v != 0f));
        Assert.Equal(0.1f, outp[expected], 5);
    }

    [Fact]
    public void Lookahead_gain_is_a_ramp_not_a_step()
    {
        // 0.5 DC, then a jump to 2.0 (needs -12.04 dB with a -6 dB ceiling)
        const float la = 10f;
        int laFrames = (int)(Rate * la / 1000);
        var data = new float[Rate];
        for (int i = 0; i < data.Length; i++) data[i] = i < 10000 ? 0.25f : 2.0f;
        var lim = new BrickWallLimiter(new ArraySource(data, Rate, 1), -6f, la, releaseMs: 500f);
        var outp = Signal.Pull(lim, Rate);

        // gain[n] = out[n] / in[n - L]
        float maxStep = 0f;
        float prev = 1f;
        for (int n = laFrames; n < 10000 + laFrames + 10; n++)
        {
            float g = outp[n] / data[n - laFrames];
            maxStep = Math.Max(maxStep, Math.Abs(g - prev));
            prev = g;
        }
        float needed = 1f - Signal.Lin(-6) / 2.0f;  // total gain drop
        // spread over L+1 samples → per-sample step ≈ needed / L
        Assert.True(maxStep < needed / laFrames * 1.5f, $"max gain step {maxStep}");
        Assert.True(Signal.Peak(outp) <= Signal.Lin(-6) + 1e-6f);
    }

    [Fact]
    public void Bypass_keeps_the_delay_and_unity_gain()
    {
        var data = Signal.Sine(Rate, 1, Rate, 440, 2.0f);
        var lim = new BrickWallLimiter(new ArraySource(data, Rate, 1), -6f, 5f) { Bypass = true };
        var outp = Signal.Pull(lim, Rate);
        int la = Rate * 5 / 1000;
        for (int i = la; i < Rate; i += 997) Assert.Equal(data[i - la], outp[i], 6);
    }

    [Fact]
    public void Changing_lookahead_while_running_never_crashes()
    {
        var lim = new BrickWallLimiter(new FuncSource(Rate, 2, (n, c) => 1.5f * MathF.Sin(n * 0.05f)), -1f, 10f);
        Exception? err = null;
        float max = 0;
        bool stop = false;
        var audio = new Thread(() =>
        {
            var buf = new float[960];
            try
            {
                while (!Volatile.Read(ref stop))
                {
                    lim.Read(buf);
                    foreach (var s in buf) max = Math.Max(max, Math.Abs(s));
                }
            }
            catch (Exception e) { err = e; }
        });
        audio.Start();
        var rnd = new Random(1);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2000 && err is null)
            lim.SetLookaheadMs(new[] { 0f, 2f, 5f, 10f, 20f, 150f }[rnd.Next(6)]);
        Volatile.Write(ref stop, true);
        audio.Join();

        Assert.Null(err);
        Assert.True(max <= Signal.Lin(-1) + 1e-6f);
    }
}
