using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PilotEars.Audio;
using Xunit;
using Xunit.Abstractions;

namespace PilotEars.Tests;

/// <summary>Runs only with PILOTEARS_HW=1 — these tests play (quiet) audio on real devices.</summary>
public sealed class HardwareFactAttribute : FactAttribute
{
    public HardwareFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("PILOTEARS_HW") != "1")
            Skip = "Hardware test — set PILOTEARS_HW=1 (plays quiet test tones on real devices).";
    }
}

// Never in parallel with anything: the CPU-heavy simulation tests running at the
// same time could starve the 30 ms real-time path and cause device-level dropouts.
[CollectionDefinition("hardware", DisableParallelization = true)]
public sealed class HardwareCollection { }

[Collection("hardware")]
public class HardwareTests
{
    private readonly ITestOutputHelper _log;
    public HardwareTests(ITestOutputHelper log)
    {
        _log = log;
        // A running Pilot Ears picks up the test tone from the source device too
        // and plays it onto the same output: on the Sim-PC (11.12.2026) the
        // G733 measured -13.4 instead of -21 dB (-18 dB from the app at pan
        // left + -21 dB from the test), and the source-signal test saw "busy".
        // Measure only on quiet devices.
        var other = Process.GetProcessesByName("PilotEars");
        try { Assert.True(other.Length == 0, $"Pilot Ears is running (pid {string.Join(", ", other.Select(p => p.Id))}): close it before the hardware tests, it plays the test tone too."); }
        finally { foreach (var p in other) p.Dispose(); }
    }

    // Device names can be overridden per machine.
    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) ?? fallback;
    private static readonly string SourceName = Env("PILOTEARS_HW_SOURCE", "Realtek Digital Output");

    private static MMDevice FindRender(string nameFragment)
    {
        var en = new MMDeviceEnumerator();
        return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                 .FirstOrDefault(d => d.FriendlyName.Contains(nameFragment, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException($"No active render device matching '{nameFragment}'.");
    }

    private static string FindRenderById(string id) => new MMDeviceEnumerator().GetDevice(id).FriendlyName;

    private static WaveFormat MixFormat(MMDevice d)
    {
        using var c = d.CreateAudioClient();
        return c.MixFormat;
    }

    /// <summary>Plays a sine on a device (like vPilot would) via the new WasapiPlayer.</summary>
    private static WasapiPlayer PlayTone(MMDevice device, double freq, float rmsDb, out WaveFormat fmt)
    {
        fmt = MixFormat(device);
        int ch = fmt.Channels, rate = fmt.SampleRate;
        float amp = Signal.Lin(rmsDb) * MathF.Sqrt(2);
        var src = new FuncSource(rate, ch, (n, _) => amp * MathF.Sin((float)(2 * Math.PI * freq * n / rate)));
        var player = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode().WithEventSync().WithLatency(40).Build();
        player.Init(new FloatWaveProvider(src, fmt));
        player.Play();
        return player;
    }

    /// <summary>Records what a render device plays (loopback), channel 0, as float.</summary>
    private sealed class LoopbackProbe : IDisposable
    {
        private readonly WasapiRecorder _rec;
        private readonly List<float> _samples = new();
        private readonly int _channels;
        public int SampleRate { get; }
        public int Discontinuities;   // the measurement recording itself glitched
        public LoopbackProbe(MMDevice device)
        {
            _rec = new WasapiRecorderBuilder().WithDevice(device).WithLoopbackCapture().WithSharedMode().Build();
            var f = _rec.WaveFormat;
            _channels = f.Channels;
            SampleRate = f.SampleRate;
            _samples.Capacity = SampleRate * 30;   // no reallocation → the probe makes no garbage itself
            if (f.BlockAlign != 4 * f.Channels) throw new NotSupportedException($"probe expects float32, got {f}");
            _rec.DataAvailable += (buf, flags, _, _) =>
            {
                var floats = MemoryMarshal.Cast<byte, float>(buf);
                bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
                if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0 && _samples.Count > 0) Interlocked.Increment(ref Discontinuities);
                lock (_samples)
                    for (int i = 0; i < floats.Length; i += _channels)
                        _samples.Add(silent ? 0f : floats[i]);
            };
            _rec.StartRecording();
        }
        public float[] Take() { lock (_samples) return _samples.ToArray(); }
        public void Dispose() { try { _rec.StopRecording(); } catch { } _rec.Dispose(); }
    }

    [HardwareFact]
    public void End_to_end_source_to_hdmi() => EndToEnd(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));

    [HardwareFact]
    public void End_to_end_to_44k1_7_1_headset() => EndToEnd(Env("PILOTEARS_HW_OUTPUT2", "G733"));

    private void EndToEnd(string outputName)
    {
        var source = FindRender(SourceName);
        var output = FindRender(outputName);
        _log.WriteLine($"source: {source.FriendlyName} ({MixFormat(source)})");
        _log.WriteLine($"output: {output.FriendlyName} ({MixFormat(output)})");

        using var engine = new AudioEngine();
        Exception? lost = null;
        engine.UnexpectedlyStopped += e => lost = e ?? new Exception("stopped");
        engine.NormalizerTargetDb = -18f;
        engine.LimiterCeilingDb = -1f;
        engine.LimiterLookaheadMs = 5f;
        engine.Start(source, output, 30);

        using var probe = new LoopbackProbe(output);
        using var tone = PlayTone(source, 1000, -30f, out _);     // a quiet pilot at -30 dB RMS
        var gcPause0 = GC.GetTotalPauseDuration(); int gc2 = GC.CollectionCount(2), gc0 = GC.CollectionCount(0);
        var sw = Stopwatch.StartNew();
        double maxPpm = 0, maxGap = 0;
        while (sw.Elapsed < TimeSpan.FromSeconds(12))
        {
            Thread.Sleep(250);
            maxPpm = Math.Max(maxPpm, Math.Abs(engine.Bridge?.DriftCorrectionPpm ?? 0));
            if (sw.Elapsed > TimeSpan.FromSeconds(1)) maxGap = Math.Max(maxGap, engine.Bridge?.TakeMaxInputGapMs() ?? 0); else engine.Bridge?.TakeMaxInputGapMs();
        }
        var bridge = engine.Bridge!;
        var limiter = engine.Limiter!;
        _log.WriteLine($"engine: in {engine.InputFormatDescription} → out {engine.OutputFormatDescription}, " +
                       $"latency ≈ {engine.EstimatedLatencyMs:F0} ms");
        _log.WriteLine($"bridge: buffered {bridge.AverageBufferedMs:F1} ms (target {bridge.TargetMs:F1}), " +
                       $"drift {bridge.DriftCorrectionPpm:F0} ppm, underruns {bridge.Underruns}, " +
                       $"resyncs {bridge.Resyncs}, drops {bridge.OverflowDrops}, longest input pause {maxGap:F0} ms; AGC {engine.CurrentAgcGainDb:F1} dB; clips {limiter.ClipCount}");

        _log.WriteLine($"GC during run: pause {(GC.GetTotalPauseDuration() - gcPause0).TotalMilliseconds:F1} ms, gen0 {GC.CollectionCount(0) - gc0}, gen2 {GC.CollectionCount(2) - gc2}, server={System.Runtime.GCSettings.IsServerGC}, mode={System.Runtime.GCSettings.LatencyMode}");
        tone.Stop();
        var rec = probe.Take();
        engine.Stop();

        Assert.Null(lost);
        // analyse the last 5 s of what arrived at the output device
        int rate = probe.SampleRate;
        Assert.True(rec.Length > rate * 8, $"only {rec.Length} samples recorded");
        var tail = rec.AsSpan(rec.Length - rate * 6, rate * 5);
        double f = Signal.Frequency(tail, rate);
        double rmsDb = Signal.Db(Signal.Rms(tail));
        double snr = BestSnr(tail.Slice(0, rate / 4), f, rate);
        int gap = Signal.LongestSilentRun(tail);
        _log.WriteLine($"output: f={f:F2} Hz, rms={rmsDb:F1} dBFS (expect ≈ -21 = -18 target, -3 dB center pan), " +
                       $"SNR={snr:F1} dB, longest silent run={gap} samples, probe glitches={probe.Discontinuities}");

        Assert.InRange(f, 999.0, 1001.0);                  // right pitch → resampling/drift OK
        Assert.InRange(rmsDb, -23.5, -18.5);               // AGC brought -30 dB up to target
        Assert.True(snr > 40, $"SNR {snr:F1} dB");
        Assert.True(gap <= 3 || probe.Discontinuities > 0, $"dropout of {gap} samples in the output (probe recorded cleanly)");
        Assert.True(bridge.Underruns <= 2, $"underruns {bridge.Underruns}");
        Assert.Equal(0, bridge.Resyncs);
        Assert.Equal(0, limiter.ClipCount);
    }

    // 2.0.4: while the push-to-talk key is held Discord goes down by its own
    // amount (1 = silent), the stronger of radio and push-to-talk wins, and the
    // volume comes back exactly. Real session (this process plays "Discord").
    [HardwareFact]
    public async Task Push_to_talk_ducks_discord_off_and_restores_it()
    {
        var device = FindRender(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));
        DuckRestoreJournal.FilePath = Path.Combine(Path.GetTempPath(), $"pilotears-journal-{Guid.NewGuid():N}.json");
        using var tone = PlayTone(device, 440, -40f, out _);
        await Task.Delay(500);
        var session = tone.SessionVolume;
        session.Volume = 0.8f;
        try
        {
            float trigger = 0f;
            bool held = false;
            using var ducker = new DiscordDucker(() => trigger)
            {
                ProcessNameMatches = Array.Empty<string>(),
                ExtraMatches = new[] { Process.GetCurrentProcess().ProcessName },
                PinnedDeviceId = device.ID,
                Enabled = false,               // radio ducking off: push-to-talk works on its own
                DuckAmount = 0.6f,
                AttackMs = 30, ReleaseMs = 200, MinHoldMs = 100, TriggerThreshold = 0.02f,
                PttEnabled = true, PttDuckAmount = 1f, PttPressedProvider = () => held,
            };
            ducker.Start();
            await Task.Delay(1500);
            Assert.True(ducker.LastDiscordSessionCount > 0, $"own session not found; seen: {ducker.LastSeenProcessNames}");

            held = true;
            await Task.Delay(700);
            _log.WriteLine($"ptt held: {session.Volume:F3}, reduction {ducker.CurrentReduction:F3}");
            Assert.True(ducker.PttHeld);
            Assert.InRange(session.Volume, 0f, 0.01f);           // Discord off
            Assert.True(File.Exists(DuckRestoreJournal.FilePath), "crash journal not written while ducked");
            held = false;
            await Task.Delay(1500);
            Assert.Equal(0.8f, session.Volume, 3);

            // both at once with radio ducking on: radio 0.6 is stronger than ptt 0.3
            ducker.Enabled = true;
            ducker.PttDuckAmount = 0.3f;
            trigger = 1f; held = true;
            await Task.Delay(700);
            _log.WriteLine($"radio+ptt: {session.Volume:F3}");
            Assert.InRange(session.Volume, 0.8f * 0.4f - 0.03f, 0.8f * 0.4f + 0.03f);
            trigger = 0f;                                      // radio ends, still transmitting: ptt 0.3
            await Task.Delay(1500);
            _log.WriteLine($"ptt only 0.3: {session.Volume:F3}");
            Assert.InRange(session.Volume, 0.8f * 0.7f - 0.03f, 0.8f * 0.7f + 0.03f);
            held = false;
            await Task.Delay(1500);
            Assert.Equal(0.8f, session.Volume, 3);

            ducker.Stop();
            Assert.False(File.Exists(DuckRestoreJournal.FilePath), "journal left behind after clean stop");
        }
        finally { session.Volume = 1f; }
    }

    // 2.0.4 (Thomas 11.12.2026: "auch MSFS und alle Zusatzprogramme ... nur
    // Discord"): Ducking lowers only Discord's own session. The master volume
    // and mute of Discord's device stay untouched, even at full ducking, so
    // MSFS and everything else on that device keep their level.
    [HardwareFact]
    public async Task Ducking_never_touches_the_device_master()
    {
        var device = FindRender(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));
        DuckRestoreJournal.FilePath = Path.Combine(Path.GetTempPath(), $"pilotears-journal-{Guid.NewGuid():N}.json");
        var ep = device.AudioEndpointVolume;
        float masterVorher = ep.MasterVolumeLevelScalar;
        bool stummVorher = ep.Mute;
        using var tone = PlayTone(device, 440, -40f, out _);
        await Task.Delay(500);
        var session = tone.SessionVolume;
        session.Volume = 0.8f;
        try
        {
            float trigger = 0f;
            using var ducker = new DiscordDucker(() => trigger)
            {
                ProcessNameMatches = Array.Empty<string>(),
                ExtraMatches = new[] { Process.GetCurrentProcess().ProcessName },
                PinnedDeviceId = device.ID,          // Discord on its own device, as on Thomas' PC
                Enabled = true, DuckAmount = 1f,     // hardest ducking (2.0.3 also muted the device here)
                AttackMs = 30, ReleaseMs = 200, MinHoldMs = 100, TriggerThreshold = 0.02f,
            };
            ducker.Start();
            await Task.Delay(1500);
            Assert.True(ducker.LastDiscordSessionCount > 0, $"own session not found; seen: {ducker.LastSeenProcessNames}");
            trigger = 1f;
            float masterMin = 1f; bool jeStumm = false;
            for (int i = 0; i < 16; i++)
            {
                await Task.Delay(50);
                masterMin = MathF.Min(masterMin, ep.MasterVolumeLevelScalar);
                jeStumm |= ep.Mute;
            }
            _log.WriteLine($"session {session.Volume:F3}, master {masterVorher:F3} -> min {masterMin:F3}, mute {jeStumm}");
            Assert.InRange(session.Volume, 0f, 0.01f);                 // Discord itself is down
            Assert.Equal(masterVorher, masterMin, 3);                  // the device is not
            Assert.Equal(stummVorher, jeStumm);
            trigger = 0f;
            await Task.Delay(1500);
            Assert.Equal(0.8f, session.Volume, 3);
            ducker.Stop();
        }
        finally { session.Volume = 1f; ep.Mute = stummVorher; ep.MasterVolumeLevelScalar = masterVorher; }
    }

    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    // A real key press (F13, sent through Windows' input queue) is assigned by
    // "capture" and then seen as held by the watcher, outside any window of ours.
    [HardwareFact]
    public async Task Capture_and_watcher_see_a_real_key_press()
    {
        const byte F13 = 0x7C;
        using var w = new PilotEars.Input.PttWatcher();
        var capture = w.CaptureAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        keybd_event(F13, 0, 0, UIntPtr.Zero);
        try
        {
            var got = await capture;
            Assert.NotNull(got);
            Assert.Equal("key:124", got!.Value.Binding.ToString());
            Assert.True(w.IsPressed(got.Value.Binding));
            _log.WriteLine($"key name: {PilotEars.Input.PttWatcher.KeyName(F13)}");
            Assert.False(string.IsNullOrEmpty(PilotEars.Input.PttWatcher.KeyName(F13)));
            keybd_event(F13, 0, 2 /* KEYEVENTF_KEYUP */, UIntPtr.Zero);
            await Task.Delay(50);
            Assert.False(w.IsPressed(got.Value.Binding));
        }
        finally { keybd_event(F13, 0, 2, UIntPtr.Zero); }

        // nothing pressed: capture gives up after its timeout
        Assert.Null(await w.CaptureAsync(TimeSpan.FromMilliseconds(400)));
    }

    [HardwareFact]
    public async Task Ducking_restores_the_exact_volume_after_many_transmissions()
    {
        // This test process plays the role of "Discord": it plays a tone on a
        // silent device and lets the ducker match its own process name. Real
        // Discord is explicitly NOT matched.
        var device = FindRender(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));
        DuckRestoreJournal.FilePath = Path.Combine(Path.GetTempPath(), $"pilotears-journal-{Guid.NewGuid():N}.json");

        using var tone = PlayTone(device, 440, -40f, out _);
        await Task.Delay(500);
        var session = tone.SessionVolume;
        session.Volume = 0.8f;
        try {

        float trigger = 0f;
        using var ducker = new DiscordDucker(() => trigger)
        {
            ProcessNameMatches = Array.Empty<string>(),
            ExtraMatches = new[] { Process.GetCurrentProcess().ProcessName },
            PinnedDeviceId = device.ID,
            DuckAmount = 0.6f,
            AttackMs = 30,
            ReleaseMs = 200,
            MinHoldMs = 100,
            TriggerThreshold = 0.02f,
        };
        ducker.Start();
        await Task.Delay(1500);   // first scan
        _log.WriteLine($"own sessions matched on device: {ducker.LastDiscordSessionCount}");
        Assert.True(ducker.LastDiscordSessionCount > 0,$"own session not found; seen: {ducker.LastSeenProcessNames}");

        for (int cycle = 0; cycle < 10; cycle++)
        {
            trigger = 1f;                       // "ATC talking"
            await Task.Delay(700);
            float ducked = session.Volume;
            if (cycle == 0)
                Assert.True(File.Exists(DuckRestoreJournal.FilePath), "crash journal not written while ducked");
            trigger = 0f;                       // transmission over
            await Task.Delay(1500);
            float restored = session.Volume;
            _log.WriteLine($"cycle {cycle}: ducked {ducked:F3}, restored {restored:F4}");
            Assert.InRange(ducked, 0.8f * 0.4f - 0.03f, 0.8f * 0.4f + 0.03f);
            Assert.Equal(0.8f, restored, 3);
        }

        ducker.Stop();
        Assert.Equal(0.8f, session.Volume, 3);
        Assert.False(File.Exists(DuckRestoreJournal.FilePath), "journal left behind after clean stop");
        }
        finally { session.Volume = 1f; }   // the engine tests share this process's session
    }

    [HardwareFact]
    public async Task Picking_a_device_never_stops_ducking_Discord_on_other_devices()
    {
        // Regression 1: in automatic mode the first scan locked onto one device;
        // Discord sessions on the other devices then left the list while ducked
        // and stayed quiet for good.
        // Regression 2 (2.0.4, 11.12.2026): a picked device kept Discord on any
        // other device from being ducked at all (Discord voice on the Jabra,
        // Realtek pinned by "Find": push-to-talk at 100 % left Discord loud).
        var devA = FindRender(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));
        var devB = FindRender(Env("PILOTEARS_HW_OUTPUT2", "G733"));
        DuckRestoreJournal.FilePath = Path.Combine(Path.GetTempPath(), $"pilotears-journal-{Guid.NewGuid():N}.json");

        using var toneA = PlayTone(devA, 440, -45f, out _);
        using var toneB = PlayTone(devB, 440, -45f, out _);
        await Task.Delay(500);
        var volA = toneA.SessionVolume; var volB = toneB.SessionVolume;
        volA.Volume = 0.9f; volB.Volume = 0.7f;
        try
        {
            float trigger = 0f;
            using var ducker = new DiscordDucker(() => trigger)
            {
                ProcessNameMatches = Array.Empty<string>(),
                ExtraMatches = new[] { Process.GetCurrentProcess().ProcessName },
                PinnedDeviceId = null,                 // automatic: every device
                DuckAmount = 0.5f, AttackMs = 30, ReleaseMs = 150, MinHoldMs = 100, TriggerThreshold = 0.02f,
            };
            ducker.Start();
            await Task.Delay(1300);
            trigger = 1f;
            await Task.Delay(2500);                    // several rescans while ducked
            _log.WriteLine($"auto mode, ducked: A {volA.Volume:F3}, B {volB.Volume:F3}");
            Assert.InRange(volA.Volume, 0.43f, 0.47f);
            Assert.InRange(volB.Volume, 0.33f, 0.37f); // both stay ducked: no self-lock any more

            ducker.PinnedDeviceId = devA.ID;           // user picks device A mid-duck
            await Task.Delay(1500);
            _log.WriteLine($"A pinned: A {volA.Volume:F3}, B {volB.Volume:F4}");
            Assert.InRange(volA.Volume, 0.43f, 0.47f);
            Assert.InRange(volB.Volume, 0.33f, 0.37f); // B is Discord too: stays ducked
            Assert.Equal(devA.ID, ducker.LastDiscordDeviceId);   // A is still the shown device
            // every device is named, the picked one first (all of them get ducked);
            // the test process may also play on further devices
            Assert.StartsWith(devA.FriendlyName + ", ", ducker.LastDiscordDeviceNames);
            Assert.Contains(devB.FriendlyName, ducker.LastDiscordDeviceNames);

            trigger = 0f;
            await Task.Delay(1500);
            Assert.Equal(0.9f, volA.Volume, 3);
            Assert.Equal(0.7f, volB.Volume, 3);

            ducker.PinnedDeviceId = devB.ID;           // B picked, A quiet before the duck
            trigger = 1f;
            await Task.Delay(2500);
            _log.WriteLine($"B pinned, ducked: A {volA.Volume:F3}, B {volB.Volume:F3}");
            Assert.InRange(volA.Volume, 0.43f, 0.47f); // ducked although B is picked
            Assert.InRange(volB.Volume, 0.33f, 0.37f);
            Assert.Equal(devB.ID, ducker.LastDiscordDeviceId);
            Assert.StartsWith(devB.FriendlyName + ", ", ducker.LastDiscordDeviceNames);

            // A picked device where Discord has no session: the shown device falls
            // back to one Discord really plays on, and its name leads the list.
            ducker.PinnedDeviceId = "{0.0.0.00000000}.{00000000-0000-0000-0000-000000000000}";
            await Task.Delay(1500);
            Assert.NotNull(ducker.LastDiscordDeviceId);
            Assert.NotEqual(ducker.PinnedDeviceId, ducker.LastDiscordDeviceId);
            string shown = FindRenderById(ducker.LastDiscordDeviceId!);
            Assert.StartsWith(shown, ducker.LastDiscordDeviceNames);
            Assert.InRange(volA.Volume, 0.43f, 0.47f); // still ducked everywhere
            Assert.InRange(volB.Volume, 0.33f, 0.37f);

            trigger = 0f;
            await Task.Delay(1500);
            ducker.Stop();
            Assert.Equal(0.9f, volA.Volume, 3);
            Assert.Equal(0.7f, volB.Volume, 3);
        }
        finally { volA.Volume = 1f; volB.Volume = 1f; }
    }

    // Fit the sine at the best frequency near the estimate. A 0.01 Hz estimation
    // error alone would otherwise cap the measurable SNR at about 30 dB.
    private static double BestSnr(ReadOnlySpan<float> x, double f0, int rate)
    {
        double best = double.MinValue;
        for (double f = f0 - 0.1; f <= f0 + 0.1; f += 0.005)
            best = Math.Max(best, Signal.SineSnrDb(x, f, rate));
        return best;
    }

    // The controller on real devices: start, meters, a lost device that comes
    // back by itself, stop. Ducking stays off (never touch the real Discord).
    [HardwareFact]
    public void Controller_runs_meters_and_reconnects_on_real_devices()
    {
        var source = FindRender(SourceName);
        var output = FindRender(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));
        var dir = Path.Combine(Path.GetTempPath(), "pilotears-hwctl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        new Settings { DuckEnabled = false, InputDeviceId = source.ID, OutputDeviceId = output.ID, LatencyMs = 60 }.Save(path);
        using var tone = PlayTone(source, 1000, -30f, out _);
        using var ctl = new Control.PilotEarsController(path, vpilotProbe: () => false, autoStart: new FakeAutoStart());
        try
        {
            var status = ctl.Start();
            Assert.True(status.Running);
            Assert.Equal(Control.ErrorCodes.AlreadyRunning, Assert.Throws<Control.ControllerException>(() => ctl.Start()).Code);

            using var tap = ctl.CreateMeterTap();
            Thread.Sleep(2500);   // let the AGC settle
            tap.Take();
            Thread.Sleep(500);
            var m = tap.Take() ?? throw new Xunit.Sdk.XunitException("no meter frames");
            _log.WriteLine($"meters: in {m.InPeakDb:F1} env {m.InEnvDb:F1} gain {m.AgcGainDb:F1} out {m.OutPeakDb:F1}");
            Assert.InRange(m.InPeakDb, -32f, -22f);   // −30 dB RMS sine ≈ −27 dBFS peak
            Assert.InRange(m.OutPeakDb, -22f, -10f);  // lifted towards −18 dB RMS

            ctl.SimulateDeviceLost();
            Assert.Equal(Control.EngineState.Reconnecting, ctl.State);
            Assert.Equal(Control.ErrorCodes.DeviceLost, ctl.Status.LastError?.Code);
            var sw = Stopwatch.StartNew();
            while (ctl.State != Control.EngineState.Running && sw.Elapsed < TimeSpan.FromSeconds(8)) Thread.Sleep(100);
            _log.WriteLine($"back after {sw.ElapsedMilliseconds} ms, attempts {ctl.Status.ReconnectAttempts}");
            Assert.Equal(Control.EngineState.Running, ctl.State);
            Assert.Null(ctl.Status.LastError);

            Assert.False(ctl.Stop().Running);
        }
        finally
        {
            ctl.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // 2.0.3: details as AeroACARS shows them — the source signal is seen while the audio
    // is still off (endpoint meter), the chain diagnostics only while it runs.
    [HardwareFact]
    public void Details_see_the_source_before_start_and_the_chain_while_running()
    {
        var source = FindRender(SourceName);
        var output = FindRender(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));
        var dir = Path.Combine(Path.GetTempPath(), "pilotears-hwdet-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        new Settings { DuckEnabled = false, InputDeviceId = source.ID, OutputDeviceId = output.ID, LatencyMs = 60 }.Save(path);
        using var ctl = new Control.PilotEarsController(path, vpilotProbe: () => false, autoStart: new FakeAutoStart());
        try
        {
            Assert.False(ctl.GetDetails().SourceSignal);   // silent source, first request starts the meter
            using (PlayTone(source, 1000, -30f, out _))
            {
                var sw = Stopwatch.StartNew();
                Control.ControllerDetails d;
                do { Thread.Sleep(200); d = ctl.GetDetails(); } while (!d.SourceSignal && sw.Elapsed < TimeSpan.FromSeconds(3));
                _log.WriteLine($"off: signal {d.SourceSignal} after {sw.ElapsedMilliseconds} ms, peak {d.SourcePeakDb} dB");
                Assert.False(ctl.IsRunning);
                Assert.True(d.SourceSignal);
                Assert.Null(d.Engine);

                ctl.Start();
                Thread.Sleep(1500);
                d = ctl.GetDetails();
                _log.WriteLine($"on: {d.Engine}");
                Assert.NotNull(d.Engine);
                Assert.Contains("Hz", d.Engine!.InputFormat);
                Assert.True(d.Engine.TargetMs > 0);
                ctl.Stop();
            }
            Thread.Sleep(2600);   // the 2 s hold has run out
            Assert.False(ctl.GetDetails().SourceSignal);
        }
        finally
        {
            ctl.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // 2.0.2: a buffer change while running restarts the chain in a radio pause (silent
    // source = pause), exactly once; a stop/start in between makes it unnecessary.
    [HardwareFact]
    public void Buffer_change_takes_effect_while_running_on_real_devices()
    {
        var source = FindRender(SourceName);
        var output = FindRender(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));
        var dir = Path.Combine(Path.GetTempPath(), "pilotears-hwbuf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        new Settings { DuckEnabled = false, InputDeviceId = source.ID, OutputDeviceId = output.ID, LatencyMs = 60, VatsimDelayMigrated = true }.Save(path);
        using var ctl = new Control.PilotEarsController(path, vpilotProbe: () => false, autoStart: new FakeAutoStart());
        try
        {
            Assert.True(ctl.Start().Running);
            Assert.Equal(30, ctl.Engine.Bridge!.TargetMs, 1);

            ctl.UpdateConfig(s => s.LatencyMs = 10);
            var sw = Stopwatch.StartNew();
            while (ctl.LatencyRestarts == 0 && sw.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(50);
            Thread.Sleep(300);   // the restart itself runs on the worker
            _log.WriteLine($"restart after {sw.ElapsedMilliseconds} ms, latency now {ctl.Status.LatencyMs} ms");
            Assert.Equal(1, ctl.LatencyRestarts);
            Assert.Equal(Control.EngineState.Running, ctl.State);
            Assert.Equal(25, ctl.Engine.Bridge!.TargetMs, 1);        // new buffer in use, no off/on
            Thread.Sleep(2000);
            Assert.Equal(1, ctl.LatencyRestarts);                    // no second restart

            ctl.UpdateConfig(s => s.LatencyMs = 60);
            ctl.Stop();
            Assert.True(ctl.Start().Running);                        // already uses 60
            Thread.Sleep(2000);
            Assert.Equal(1, ctl.LatencyRestarts);                    // the pending restart was dropped
            Assert.Equal(30, ctl.Engine.Bridge!.TargetMs, 1);
            Assert.False(ctl.Stop().Running);
        }
        finally
        {
            ctl.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [HardwareFact]
    public async Task Pipe_bypass_and_test_tone_on_real_devices()
    {
        var source = FindRender(SourceName);
        var output = FindRender(Env("PILOTEARS_HW_OUTPUT", "ARZOPA"));
        var dir = Path.Combine(Path.GetTempPath(), "pilotears-hwpipe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        new Settings { DuckEnabled = false, InputDeviceId = source.ID, OutputDeviceId = output.ID, LatencyMs = 60 }.Save(path);
        var pipeName = "PilotEars.hwtest." + Guid.NewGuid().ToString("N");
        using var ctl = new Control.PilotEarsController(path, vpilotProbe: () => false, autoStart: new FakeAutoStart());
        using var server = new Control.PipeServer(ctl, "hw", pipeName);
        server.Start();
        try
        {
            using (var c = new LineClient(pipeName))
            {
                Assert.True((await c.Call("start"))["result"]!["running"]!.GetValue<bool>());
                Assert.True((await c.Call("setBypass", new JsonObject { ["on"] = true }))["result"]!["bypass"]!.GetValue<bool>());
                Assert.True(ctl.Bypass);
                Assert.False((await c.Call("setBypass", new JsonObject { ["on"] = false }))["result"]!["bypass"]!.GetValue<bool>());

                var sw = Stopwatch.StartNew();
                var tone = await c.Call("playTestTone");
                _log.WriteLine($"test tone: {tone.ToJsonString()} in {sw.ElapsedMilliseconds} ms");
                Assert.True(tone["ok"]!.GetValue<bool>());
                Assert.Equal(output.ID, tone["result"]!["deviceId"]!.GetValue<string>());

                // stop ends the comparison
                Assert.True((await c.Call("setBypass", new JsonObject { ["on"] = true }))["result"]!["bypass"]!.GetValue<bool>());
                Assert.False((await c.Call("stop"))["result"]!["bypass"]!.GetValue<bool>());
                Assert.True((await c.Call("start"))["result"]!["running"]!.GetValue<bool>());

                Assert.True((await c.Call("setBypass", new JsonObject { ["on"] = true }))["result"]!["bypass"]!.GetValue<bool>());
            }   // hangs up while holding A/B
            var wait = Stopwatch.StartNew();
            while (ctl.Bypass && wait.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(50);
            Assert.False(ctl.Bypass);
            Assert.True(ctl.IsRunning);
            ctl.Stop();
        }
        finally
        {
            server.Dispose();
            ctl.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>Bare JSON-lines client: one request, wait for its reply (events skipped).</summary>
    private sealed class LineClient : IDisposable
    {
        private readonly System.IO.Pipes.NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private int _id;

        public LineClient(string name)
        {
            _pipe = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            _pipe.Connect(5000);
            _reader = new StreamReader(_pipe, new System.Text.UTF8Encoding(false));
        }

        public async Task<JsonObject> Call(string cmd, JsonObject? args = null)
        {
            int id = ++_id;
            var req = new JsonObject { ["id"] = id, ["cmd"] = cmd };
            if (args is not null) req["args"] = args;
            var bytes = System.Text.Encoding.UTF8.GetBytes(req.ToJsonString() + "\n");
            await _pipe.WriteAsync(bytes);
            await _pipe.FlushAsync();
            while (true)
            {
                var line = await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) ?? throw new IOException("pipe closed");
                var msg = JsonNode.Parse(line)!.AsObject();
                if (msg["event"] is null && msg["id"]?.GetValue<int>() == id) return msg;
            }
        }

        public void Dispose() => _pipe.Dispose();
    }
}