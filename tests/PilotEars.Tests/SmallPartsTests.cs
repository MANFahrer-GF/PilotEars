using PilotEars.Audio;
using PilotEars.Input;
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

    // 2.0.4: the push-to-talk key as text, and the stronger reduction wins.
    [Fact]
    public void Ptt_binding_round_trips_and_refuses_nonsense()
    {
        var dev = Guid.Parse("6f1d2b60-d5a0-11cf-bfc7-444553540000");
        foreach (var text in new[] { "key:20", "key:124", "mouse:4", "mouse:6", $"joy:{dev:D}:0", $"joy:{dev:D}:127" })
        {
            Assert.True(PilotEars.Input.PttBinding.TryParse(text, out var b), text);
            Assert.Equal(text, b.ToString());
        }
        Assert.Equal(PilotEars.Input.PttKind.Mouse, PilotEars.Input.PttBinding.ForKey(0x05).Kind);
        Assert.Equal(PilotEars.Input.PttKind.Key, PilotEars.Input.PttBinding.ForKey(0x7C).Kind);
        // left/right mouse button click the UI; mouse/key must match the code; buttons 0–127; a real device
        foreach (var bad in new[] { null, "", "key:1", "key:2", "mouse:20", "key:4", "key:255", "key:-3", "key:x",
                                    $"joy:{dev:D}:128", $"joy:{Guid.Empty:D}:3", "joy:abc:1", "capture", "key:20:1" })
            Assert.False(PilotEars.Input.PttBinding.TryParse(bad, out _), bad ?? "null");
    }

    [Fact]
    public void Ducker_reduction_takes_the_stronger_of_radio_and_push_to_talk()
    {
        Assert.Equal(0.5f, DiscordDucker.Reduction(1f, 0.5f, 0f, 1f), 4);   // radio only
        Assert.Equal(1f, DiscordDucker.Reduction(1f, 0.5f, 1f, 1f), 4);     // transmitting: Discord off
        Assert.Equal(0.5f, DiscordDucker.Reduction(1f, 0.5f, 1f, 0.3f), 4); // radio stronger
        Assert.Equal(0.3f, DiscordDucker.Reduction(0f, 0.5f, 1f, 0.3f), 4); // push-to-talk only
        Assert.Equal(0f, DiscordDucker.Reduction(0f, 0.5f, 0f, 1f), 4);

        // envelope: attack reaches the target, the release tail snaps to 0
        float e = 0f;
        for (int i = 0; i < 20; i++) e = DiscordDucker.Envelope(e, 1f, 20, 30, 400);
        Assert.True(e > 0.99f);
        for (int i = 0; i < 200 && e > 0f; i++) e = DiscordDucker.Envelope(e, 0f, 20, 30, 400);
        Assert.Equal(0f, e);
    }

    // Sim-PC 11.12.2026: a panel switch left ON was taken as the PTT key at once,
    // because DirectInput first reported all buttons up. Held buttons seen while
    // settling count as held, so only a real new press is taken.
    [Fact]
    public void Buttons_held_while_settling_are_not_taken_as_a_press()
    {
        var held = new bool[4];
        PttWatcher.MarkHeld(held, new[] { false, false, false, false });   // first report after Acquire: all up
        PttWatcher.MarkHeld(held, new[] { false, true, false, false });    // the latched switch shows up
        PttWatcher.MarkHeld(held, new[] { false, false, false, false });   // a later blip does not clear it
        Assert.Equal(new[] { false, true, false, false }, held);
        Assert.True(PttWatcher.SettleRounds * PttWatcher.SettleStepMs >= 150);
    }

    [Fact]
    public void Function_keys_without_a_windows_name_still_read_F13_to_F24()
    {
        Assert.Equal("F13", PttWatcher.FallbackName(0x7C));
        Assert.Equal("F24", PttWatcher.FallbackName(0x87));
        Assert.Equal("F1", PttWatcher.FallbackName(0x70));
        Assert.Null(PttWatcher.FallbackName(0x88));
        Assert.Null(PttWatcher.FallbackName(0x41));
    }
}
