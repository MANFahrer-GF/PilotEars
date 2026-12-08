using PilotEars.Audio;
using Xunit;

namespace PilotEars.Tests;

public class SmallPartsTests
{
    private const int Rate = 48000;

    [Theory]
    [InlineData(-1f)]
    [InlineData(-0.4f)]
    [InlineData(0f)]
    [InlineData(0.7f)]
    [InlineData(1f)]
    public void Panner_is_constant_power(float pan)
    {
        var p = new Panner(new ArraySource(Signal.Sine(Rate, 1, Rate, 440, 0.5f), Rate, 1), pan);
        var outp = Signal.Pull(p, Rate * 2);
        double l = Signal.Rms(Signal.Channel(outp, 2, 0)), r = Signal.Rms(Signal.Channel(outp, 2, 1));
        double mono = 0.5 / Math.Sqrt(2);
        Assert.Equal(mono * mono, l * l + r * r, 6);
        if (pan == 0f) Assert.Equal(l, r, 6);
        if (pan == -1f) Assert.True(r < 1e-6);
    }

    [Fact]
    public void ChannelMapper_puts_stereo_on_front_left_right_of_7_1()
    {
        var stereo = new FuncSource(Rate, 2, (n, c) => c == 0 ? 0.25f : -0.5f);
        var m = new ChannelMapper(stereo, 8);
        var outp = Signal.Pull(m, 8 * 100);
        for (int f = 0; f < 100; f++)
        {
            Assert.Equal(0.25f, outp[f * 8]);
            Assert.Equal(-0.5f, outp[f * 8 + 1]);
            for (int c = 2; c < 8; c++) Assert.Equal(0f, outp[f * 8 + c]);
        }
    }

    [Fact]
    public void LevelTap_peak_hold_never_misses_a_transient()
    {
        var data = new float[Rate];
        data[12345] = 0.9f;
        var tap = new InputLevelTap(new ArraySource(data, Rate, 1));
        var buf = new float[480];
        for (int i = 0; i < 100; i++) tap.Read(buf);   // many blocks, transient in one of them
        Assert.Equal(0.9f, tap.TakePeak());
        Assert.Equal(0f, tap.TakePeak());               // reset after taking
    }

    [Fact]
    public void Ducking_never_drifts_over_a_long_session()
    {
        var t = new DuckVolumeTracker<uint>();
        float vol = 0.8f;
        var rnd = new Random(5);

        for (int cycle = 0; cycle < 1000; cycle++)
        {
            // attack → hold → exponential release, like the real 20 ms loop
            float duck = 0f;
            for (int i = 0; i < 60; i++)
            {
                float target = i < 30 ? 1f : 0f;
                float coef = target > duck ? 20f / 30f : 20f / (300f + rnd.Next(300));
                duck += (target - duck) * Math.Min(1f, coef);
                if (target == 0f && duck < 0.002f) duck = 0f;
                if (t.Update(1, vol, duck, 0.6f) is float w) vol = w;
            }
            // settle at idle
            for (int i = 0; i < 5; i++) if (t.Update(1, vol, 0f, 0.6f) is float w) vol = w;
        }
        Assert.Equal(0.8f, vol, 4);
    }

    [Fact]
    public void Ducking_adopts_a_manual_volume_change()
    {
        var t = new DuckVolumeTracker<uint>();
        float vol = 0.8f;
        if (t.Update(1, vol, 1f, 0.5f) is float w) vol = w;
        Assert.Equal(0.4f, vol, 4);

        // user drags Discord to 0.3 in the mixer while ducked, then radio stops
        vol = 0.3f;
        Assert.Null(t.Update(1, vol, 0f, 0.5f));
        Assert.True(t.TryGetOriginal(1, out var orig));
        Assert.Equal(0.3f, orig, 4);

        // next duck uses the new level
        if (t.Update(1, vol, 1f, 0.5f) is float w2) vol = w2;
        Assert.Equal(0.15f, vol, 4);
    }
}
