using System.Diagnostics;
using PilotEars.Input;
using Xunit;

namespace PilotEars.Tests;

/// <summary>
/// The joystick side runs on its own thread (Sim-PC 11.12.2026: a DirectInput
/// Acquire hung). These fakes stand in for DirectInput and the keyboard.
/// </summary>
public class PttWatcherTests
{
    private sealed class FakePad(FakeSource src) : IPad
    {
        public bool[] Buttons()
        {
            if (src.Lost) throw new InvalidOperationException("unplugged");
            lock (src.Buttons) return (bool[])src.Buttons.Clone();
        }
        public void Dispose() { }
    }

    private sealed class FakeSource : IPadSource
    {
        public static readonly Guid Stick = Guid.Parse("8a87b7e0-e81a-11f1-8015-444553540000");
        public readonly bool[] Buttons = new bool[32];
        public volatile bool Lost, HangOnOpen;
        public int Opens;
        public readonly ManualResetEventSlim Release = new(false);
        public IReadOnlyList<(Guid Guid, string Name)> Attached() => new[] { (Stick, "Honeycomb Alpha") };
        public bool IsAttached(Guid guid) => guid == Stick && !Lost;
        public IPad Open(Guid guid)
        {
            Interlocked.Increment(ref Opens);
            if (HangOnOpen) Release.Wait();          // a driver that never returns
            return new FakePad(this);
        }
        public void Set(int i, bool down) { lock (Buttons) Buttons[i] = down; }
        public void Dispose() { }
    }

    private static readonly PttBinding Button4 = new(PttKind.Joystick, 3, FakeSource.Stick);

    private static async Task<bool> Until(Func<bool> cond, int ms = 1000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; await Task.Delay(10); }
        return cond();
    }

    [Fact]
    public async Task A_joystick_press_is_seen_and_released()
    {
        var src = new FakeSource();
        using var w = new PttWatcher(() => src, _ => false);
        Assert.False(w.IsPressed(Button4));
        src.Set(3, true);
        Assert.True(await Until(() => w.IsPressed(Button4)));
        src.Set(3, false);
        Assert.True(await Until(() => !w.IsPressed(Button4)));
        // another button of the same stick does not count
        src.Set(4, true);
        await Task.Delay(100);
        Assert.False(w.IsPressed(Button4));
    }

    [Fact]
    public async Task An_unplugged_stick_reads_not_pressed_and_comes_back()
    {
        var src = new FakeSource();
        using var w = new PttWatcher(() => src, _ => false);
        src.Set(3, true);
        Assert.True(await Until(() => w.IsPressed(Button4)));
        src.Lost = true;
        Assert.True(await Until(() => !w.IsPressed(Button4)));
        src.Lost = false;
        Assert.True(await Until(() => w.IsPressed(Button4), PttWatcher.RetryMs + 1500));
    }

    [Fact]
    public async Task A_hanging_driver_never_blocks_the_caller_and_keys_still_capture()
    {
        var src = new FakeSource { HangOnOpen = true };
        var keys = new HashSet<int>();
        using var w = new PttWatcher(() => src, vk => { lock (keys) return keys.Contains(vk); });
        try
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++) Assert.False(w.IsPressed(Button4));   // the ducker's tick
            Assert.True(sw.ElapsedMilliseconds < 200, $"IsPressed took {sw.ElapsedMilliseconds} ms");
            Assert.True(await Until(() => !w.ThreadAlive, PttWatcher.HungMs + 1000));
            w.IsPressed(Button4);
            Assert.Equal(1, w.Restarts);                                          // one new thread, not one per tick

            // "assign key" still works through the keyboard
            var capture = w.CaptureAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(100);
            lock (keys) keys.Add(0x7C);
            var got = await capture;
            Assert.Equal("key:124", got!.Value.Binding.ToString());
        }
        finally { src.Release.Set(); }
    }

    [Fact]
    public async Task Capture_ignores_a_latched_switch_and_takes_the_next_button()
    {
        var src = new FakeSource();
        src.Set(1, true);                                   // panel switch left ON
        using var w = new PttWatcher(() => src, _ => false);
        var capture = w.CaptureAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(PttWatcher.SettleRounds * PttWatcher.SettleStepMs + 150);
        Assert.False(capture.IsCompleted);
        // Press button 4 like a person would: if the watcher was still settling
        // (a loaded test machine starts its thread late) the press counts as held
        // and is ignored by design, so let go and press again. Pressing once at
        // a fixed time was red on the Sim-PC under load (11.12.2026).
        for (int i = 0; i < 20 && !capture.IsCompleted; i++)
        {
            src.Set(3, true);
            await Task.WhenAny(capture, Task.Delay(100));
            if (!capture.IsCompleted) { src.Set(3, false); await Task.Delay(60); }
        }
        var got = await capture;
        Assert.NotNull(got);
        Assert.Equal(Button4, got!.Value.Binding);
        Assert.Equal("Honeycomb Alpha", got.Value.DeviceName);
    }

    [Fact]
    public async Task Capture_times_out_and_a_cancel_ends_it()
    {
        var src = new FakeSource();
        using var w = new PttWatcher(() => src, _ => false);
        Assert.Null(await w.CaptureAsync(TimeSpan.FromMilliseconds(300)));
        using var cts = new CancellationTokenSource(100);
        var sw = Stopwatch.StartNew();
        Assert.Null(await w.CaptureAsync(TimeSpan.FromSeconds(10), cts.Token));
        Assert.True(sw.ElapsedMilliseconds < 1000);
    }
}
