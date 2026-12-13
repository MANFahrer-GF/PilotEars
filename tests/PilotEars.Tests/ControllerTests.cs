using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PilotEars.Control;
using Xunit;

namespace PilotEars.Tests;

/// <summary>Stands in for the Run key: tests never touch the real autostart.</summary>
internal sealed class FakeAutoStart : IAutoStart
{
    public bool IsEnabled { get; set; }
    public bool Refuse { get; set; }
    public int Writes { get; private set; }
    public bool SetEnabled(bool enable)
    {
        Writes++;
        if (!Refuse) IsEnabled = enable;
        return IsEnabled == enable;
    }
}

/// <summary>The controller without any window: what AeroACARS and the window rely on.</summary>
public class ControllerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pilotears-ctl-" + Guid.NewGuid().ToString("N"));
    private string SettingsPath => Path.Combine(_dir, "settings.json");

    public ControllerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private readonly FakeAutoStart _autoStart = new();

    private PilotEarsController Create(Settings? initial = null)
    {
        // ducking off: a test must never touch the real Discord volume
        (initial ?? new Settings { DuckEnabled = false }).Save(SettingsPath);
        return new PilotEarsController(SettingsPath, vpilotProbe: () => false, autoStart: _autoStart);
    }

    private static string Code(Action a) => Assert.Throws<ControllerException>(a).Code;

    [Fact]
    public void Starts_off_and_refuses_to_start_without_devices()
    {
        using var ctl = Create();
        Assert.Equal(EngineState.Off, ctl.State);
        Assert.Equal(ErrorCodes.NoDevices, Code(() => ctl.Start()));
        Assert.Equal(ErrorCodes.NoDevices, ctl.Status.LastError?.Code);
        Assert.False(ctl.IsRunning);
    }

    [Fact]
    public void Details_while_off_have_no_chain_and_no_signal()
    {
        using var ctl = Create();
        var d = ctl.GetDetails();
        Assert.Null(d.Engine);
        Assert.False(d.SourceSignal);
        Assert.Equal(MeterSnapshot.FloorDb, d.SourcePeakDb);
        Assert.False(d.Discord.Found);
        Assert.False(d.Discord.Ducking);
    }

    [Fact]
    public void Source_signal_holds_two_seconds_and_the_peak_resets_per_request()
    {
        using var ctl = Create();
        long now = Environment.TickCount64;
        ctl.RecordSourcePeakForTest(0.5f, now);           // ≈ -6 dB: vPilot plays
        var d = ctl.GetDetails();
        Assert.True(d.SourceSignal);
        Assert.Equal(-6.0, d.SourcePeakDb, 1);
        Assert.Equal(MeterSnapshot.FloorDb, ctl.GetDetails().SourcePeakDb);   // taken by the first request
        ctl.RecordSourcePeakForTest(0.0005f, now);        // ≈ -66 dB: noise, not a signal
        Assert.Equal(-66.0, ctl.GetDetails().SourcePeakDb, 1);
        Assert.True(PilotEarsController.SourceSignalActive(now + 1999, now));
        Assert.False(PilotEarsController.SourceSignalActive(now + 2000, now));
        Assert.False(PilotEarsController.SourceSignalActive(now, 0));   // never heard anything
    }

    [Fact]
    public void Same_or_unknown_devices_give_fixed_error_codes()
    {
        using (var ctl = Create(new Settings { DuckEnabled = false, InputDeviceId = "x", OutputDeviceId = "X" }))
            Assert.Equal(ErrorCodes.SameDevice, Code(() => ctl.Start()));
        using (var ctl = Create(new Settings { DuckEnabled = false, InputDeviceId = "gone-1", OutputDeviceId = "gone-2" }))
            Assert.Equal(ErrorCodes.DeviceNotFound, Code(() => ctl.Start()));
    }

    [Fact]
    public void Invalid_values_are_rejected_and_nothing_changes()
    {
        using var ctl = Create();
        var before = JsonSerializer.Serialize(ctl.Config);

        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.UpdateConfig(s => s.NormalizerTargetDb = -40)));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.UpdateConfig(s => s.LimiterCeilingDb = float.NaN)));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["pan"] = 2 })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["language"] = "FR" })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["noSuchSetting"] = 1 })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["latencyMs"] = "fast" })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["latencyMs"] = 30.5 })));
        Assert.Equal(ErrorCodes.DeviceNotFound, Code(() => ctl.SetConfig(new JsonObject { ["outputDeviceId"] = "no-such-device" })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.UpdateConfig(s => s.CustomPresets.Add(new PresetData { Name = "" }))));

        Assert.Equal(before, JsonSerializer.Serialize(ctl.Config));
    }

    [Fact]
    public void Old_out_of_range_values_do_not_block_other_changes()
    {
        using var ctl = Create(new Settings { DuckEnabled = false, LimiterReleaseMs = 1000 });   // beyond today's 500
        ctl.SetConfig(new JsonObject { ["pan"] = 0.5 });
        Assert.Equal(0.5f, ctl.Config.Pan);
        Assert.Equal(1000f, ctl.Config.LimiterReleaseMs);
    }

    [Fact]
    public void SetConfig_is_case_insensitive_and_saved_immediately()
    {
        using var ctl = Create();
        var result = ctl.SetConfig(new JsonObject { ["NormalizerTargetDb"] = -12, ["duckAmount"] = 0.25 });
        Assert.Equal(-12f, result.NormalizerTargetDb);
        var onDisk = Settings.Load(SettingsPath);
        Assert.Equal(-12f, onDisk.NormalizerTargetDb);
        Assert.Equal(0.25f, onDisk.DuckAmount);
    }

    [Fact]
    public void Config_json_uses_camel_case_names()
    {
        using var ctl = Create();
        var names = ConfigRules.ToJson(ctl.Config).Select(p => p.Key).ToList();
        Assert.Contains("normalizerTargetDb", names);
        Assert.Contains("customPresets", names);
        Assert.DoesNotContain("NormalizerTargetDb", names);
    }

    [Fact]
    public void Vatsim_mode_keeps_the_delay_short_for_live_talk()
    {
        // ≈ buffer + look-ahead: 60 + 10 = 70 ms (2.0.1: 170 + 150 = 320 ms)
        var m = Presets.Builtin("VATSIM")!.Value;
        Assert.True(m.Latency + m.Lookahead <= 80, $"VATSIM delay {m.Latency + m.Lookahead} ms");
    }

    [Fact]
    public void Untouched_old_vatsim_settings_move_to_the_new_mode_on_load()
    {
        var old = new Settings { DuckEnabled = false, NormalizerTargetDb = -18, LimiterCeilingDb = -3, LimiterReleaseMs = 200, LimiterLookaheadMs = 150, LatencyMs = 170 };
        using var ctl = Create(old);
        Assert.Equal(10f, ctl.Config.LimiterLookaheadMs);
        Assert.Equal(60, ctl.Config.LatencyMs);
        Assert.Equal("VATSIM", ctl.ActivePreset);
        // saved right at load (before any Dispose, which saves anyway): a crash keeps it
        var onDisk = Settings.Load(SettingsPath);
        Assert.Equal(60, onDisk.LatencyMs);
        Assert.True(onDisk.VatsimDelayMigrated);
    }

    [Fact]
    public void Target_above_minus_12_is_stored_as_minus_12_and_old_clients_keep_working()
    {
        // Above -12 dB the limiter took the extra level right back (Thomas 13.12.2026).
        // API 1 accepted up to -6: still accepted, stored as -12, the reply says so.
        using var ctl = Create();
        Assert.Equal(-12f, ctl.SetConfig(new JsonObject { ["normalizerTargetDb"] = -6 }).NormalizerTargetDb);
        Assert.Equal(-12f, ctl.Config.NormalizerTargetDb);
        ctl.SetConfig(new JsonObject { ["normalizerTargetDb"] = -20 });
        Assert.Equal(-12f, ctl.SetConfig(new JsonObject { ["normalizerTargetDb"] = -11 }).NormalizerTargetDb);
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["normalizerTargetDb"] = -5 })));
        ctl.SetConfig(new JsonObject { ["normalizerTargetDb"] = -12 });
        Assert.Equal(-12f, ctl.Config.NormalizerTargetDb);
        ctl.SetConfig(new JsonObject { ["normalizerTargetDb"] = -30 });
        Assert.Equal(-30f, ctl.Config.NormalizerTargetDb);
        var preset = new JsonArray(new JsonObject { ["name"] = "Laut", ["targetDb"] = -8, ["ceilingDb"] = -1, ["releaseMs"] = 50, ["lookaheadMs"] = 5, ["pan"] = 0 });
        Assert.Equal(-12f, ctl.SetConfig(new JsonObject { ["customPresets"] = preset }).CustomPresets.Single().TargetDb);
        // the stored preset is resent unchanged (AeroACARS deletes another one): no error
        var zwei = new JsonArray(new JsonObject { ["name"] = "Laut", ["targetDb"] = -12, ["ceilingDb"] = -1, ["releaseMs"] = 50, ["lookaheadMs"] = 5, ["pan"] = 0 });
        Assert.Single(ctl.SetConfig(new JsonObject { ["customPresets"] = zwei }).CustomPresets);
        var zuLaut = new JsonArray(new JsonObject { ["name"] = "Zu laut", ["targetDb"] = -5, ["ceilingDb"] = -1, ["releaseMs"] = 50, ["lookaheadMs"] = 5, ["pan"] = 0 });
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["customPresets"] = zuLaut })));
    }

    [Fact]
    public void Old_target_above_minus_12_moves_to_the_top_on_load_with_its_presets()
    {
        var old = new Settings
        {
            DuckEnabled = false, VatsimDelayMigrated = true, NormalizerTargetDb = -6,
            CustomPresets = { new PresetData { Name = "Laut", TargetDb = -8, CeilingDb = -1, ReleaseMs = 50, LookaheadMs = 5 },
                              new PresetData { Name = "Leise", TargetDb = -24, CeilingDb = -1, ReleaseMs = 50, LookaheadMs = 5 } },
        };
        using var ctl = Create(old);
        Assert.Equal(-12f, ctl.Config.NormalizerTargetDb);
        Assert.Equal(new[] { -12f, -24f }, ctl.Config.CustomPresets.Select(p => p.TargetDb));
        var onDisk = Settings.Load(SettingsPath);   // saved right at load
        Assert.Equal(-12f, onDisk.NormalizerTargetDb);
        Assert.Equal(-12f, onDisk.CustomPresets[0].TargetDb);
        // the moved preset can still be applied and saved alongside others
        ctl.ApplyPreset("Laut", custom: true);
        Assert.Equal(-12f, ctl.Config.NormalizerTargetDb);
    }

    [Fact]
    public void Old_values_picked_again_after_the_migration_stay()
    {
        var chosen = new Settings { DuckEnabled = false, NormalizerTargetDb = -18, LimiterCeilingDb = -3, LimiterReleaseMs = 200, LimiterLookaheadMs = 150, LatencyMs = 170, VatsimDelayMigrated = true };
        using var ctl = Create(chosen);
        Assert.Equal(150f, ctl.Config.LimiterLookaheadMs);
        Assert.Equal(170, ctl.Config.LatencyMs);
    }

    [Fact]
    public void Ptt_settings_are_checked_and_capture_is_no_value()
    {
        using var ctl = Create();
        Assert.False(ctl.Config.PttDuckEnabled);                  // off until the user turns it on
        Assert.Equal(1f, ctl.Config.PttDuckAmount);               // then Discord goes off
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["pttDuckAmount"] = 1.5 })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["pttBinding"] = "key:1" })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["pttDeviceName"] = "x" })));   // internal

        ctl.SetConfig(new JsonObject { ["pttDuckEnabled"] = true, ["pttDuckAmount"] = 0.7, ["pttBinding"] = "key:124" });
        Assert.Equal("key:124", ctl.Config.PttBinding);
        Assert.Equal(0.7f, ctl.Config.PttDuckAmount, 3);
        var i = ctl.GetPttInfo();
        Assert.Equal("key", i.Kind);
        Assert.Equal(124, i.Code);
        Assert.False(i.Capturing);

        // "capture" starts assigning and keeps the old key until a new one is pressed
        ctl.SetConfig(new JsonObject { ["pttBinding"] = "capture" });
        Assert.Equal("key:124", ctl.Config.PttBinding);
        Assert.True(ctl.GetPttInfo().Capturing);
        ctl.SetConfig(new JsonObject { ["pttBinding"] = "key:124" });   // an explicit key ends the capture (AeroACARS "Cancel")
        Assert.False(ctl.GetPttInfo().Capturing);
        ctl.SetConfig(new JsonObject { ["pttBinding"] = "capture" });
        ctl.CancelPttCapture();
        Assert.False(ctl.GetPttInfo().Capturing);

        // a joystick name belongs to its key: a new key from outside drops it
        ctl.UpdateConfig(s => { s.PttBinding = "joy:6f1d2b60-d5a0-11cf-bfc7-444553540000:4"; s.PttDeviceName = "Yoke"; });
        var j = ctl.GetPttInfo();
        Assert.Equal(("joystick", "Yoke", 5), (j.Kind, j.Device, j.Button));
        ctl.SetConfig(new JsonObject { ["pttBinding"] = "" });
        Assert.Null(ctl.Config.PttBinding);
        Assert.Null(ctl.Config.PttDeviceName);
        Assert.Null(ctl.GetPttInfo().Binding);
    }

    [Fact]
    public void The_migration_marker_cannot_be_reset_from_outside()
    {
        using var ctl = Create();
        Assert.True(ctl.Config.VatsimDelayMigrated);
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["vatsimDelayMigrated"] = false })));
        ctl.SetConfig(new JsonObject { ["normalizerTargetDb"] = -16 });   // other fields keep it
        Assert.True(ctl.Config.VatsimDelayMigrated);
    }

    [Fact]
    public void Buffer_restart_waits_for_settling_and_a_radio_pause_and_runs_once()
    {
        using var ctl = Create();
        ctl.ScheduleLatencyRestartForTest(1000);
        ctl.CheckLatencyRestart(900, quiet: true);    // not settled
        ctl.CheckLatencyRestart(1000, quiet: false);  // radio audio
        ctl.CheckLatencyRestart(1100, quiet: true);   // pause starts
        ctl.CheckLatencyRestart(1399, quiet: true);   // 299 ms quiet
        Assert.Equal(0, ctl.LatencyRestarts);
        ctl.CheckLatencyRestart(1400, quiet: true);   // 300 ms quiet
        Assert.Equal(1, ctl.LatencyRestarts);
        ctl.CheckLatencyRestart(2000, quiet: true);   // nothing pending any more
        Assert.Equal(1, ctl.LatencyRestarts);
    }

    [Fact]
    public void Radio_audio_in_between_restarts_the_pause()
    {
        using var ctl = Create();
        ctl.ScheduleLatencyRestartForTest(1000);
        ctl.CheckLatencyRestart(1000, quiet: true);
        ctl.CheckLatencyRestart(1200, quiet: false);  // someone talks
        ctl.CheckLatencyRestart(1250, quiet: true);
        ctl.CheckLatencyRestart(1500, quiet: true);   // only 250 ms since the talk
        Assert.Equal(0, ctl.LatencyRestarts);
        ctl.CheckLatencyRestart(1550, quiet: true);
        Assert.Equal(1, ctl.LatencyRestarts);
    }

    [Fact]
    public void A_stop_forgets_the_measured_pause()
    {
        using var ctl = Create();
        ctl.ScheduleLatencyRestartForTest(1000);
        ctl.CheckLatencyRestart(1000, quiet: true);   // quiet since 1000
        ctl.Stop();                                   // the pause before a stop says nothing
        ctl.CheckLatencyRestart(5000, quiet: true);   // a new pause begins here
        Assert.Equal(0, ctl.LatencyRestarts);
    }

    [Fact]
    public void Hand_tuned_settings_are_not_migrated()
    {
        // same as old VATSIM but a buffer the user picked himself
        var mine = new Settings { DuckEnabled = false, NormalizerTargetDb = -18, LimiterCeilingDb = -3, LimiterReleaseMs = 200, LimiterLookaheadMs = 150, LatencyMs = 120 };
        using var ctl = Create(mine);
        Assert.Equal(150f, ctl.Config.LimiterLookaheadMs);
        Assert.Equal(120, ctl.Config.LatencyMs);
    }

    [Theory]
    [InlineData(1000, 0, 500, false)]     // nothing pending
    [InlineData(1000, 1200, 500, false)]  // change not settled yet (slider still moving)
    [InlineData(1000, 900, 0, false)]     // radio audio right now
    [InlineData(1000, 900, 800, false)]   // quiet only 200 ms
    [InlineData(1000, 900, 700, true)]    // settled and quiet 300 ms
    public void Buffer_change_restarts_only_when_settled_and_in_a_radio_pause(long now, long due, long quietSince, bool restart) =>
        Assert.Equal(restart, PilotEarsController.LatencyRestartDue(now, due, quietSince));

    [Fact]
    public void Presets_apply_track_and_clear()
    {
        using var ctl = Create();
        Assert.Equal(ErrorCodes.PresetNotFound, Code(() => ctl.ApplyPreset("Nope")));

        ctl.ApplyPreset("VATSIM");
        Assert.Equal("VATSIM", ctl.ActivePreset);
        Assert.False(ctl.ActivePresetIsCustom);
        Assert.Equal(-18f, ctl.Config.NormalizerTargetDb);
        Assert.Equal(10f, ctl.Config.LimiterLookaheadMs);
        Assert.Equal(60, ctl.Config.LatencyMs);

        ctl.UpdateConfig(s => s.NormalizerTargetDb = -20);   // hand-tuned: no longer VATSIM
        Assert.Null(ctl.ActivePreset);

        ctl.UpdateConfig(s => s.CustomPresets.Add(new PresetData { Name = "Mine", TargetDb = -14, CeilingDb = -2, ReleaseMs = 80, LookaheadMs = 10, Pan = -0.3f }));
        ctl.ApplyPreset("mine");
        Assert.Equal("Mine", ctl.ActivePreset);
        Assert.True(ctl.ActivePresetIsCustom);
        Assert.Equal(-0.3f, ctl.Config.Pan);
        Assert.Contains(ctl.ListPresets(), p => p.Name == "Mine" && !p.BuiltIn);
        Assert.Contains(ctl.ListPresets(), p => p.Name == "VATSIM" && p.BuiltIn);
    }

    [Fact]
    public void Matching_values_light_up_the_builtin_mode_on_load()
    {
        using var ctl = Create(new Settings { DuckEnabled = false, NormalizerTargetDb = -15, LimiterCeilingDb = -3, LimiterReleaseMs = 50, LimiterLookaheadMs = 5 });
        Assert.Equal("Live", ctl.ActivePreset);
    }

    [Fact]
    public void Status_and_config_events_fire_with_their_source()
    {
        using var ctl = Create();
        var statuses = new List<ControllerStatus>();
        object? seenSource = "none";
        ctl.StatusChanged += statuses.Add;
        ctl.ConfigChanged += (_, src) => seenSource = src;

        var me = new object();
        ctl.ApplyPreset("Aggressive", source: me);
        Assert.Same(me, seenSource);
        Assert.Contains(statuses, s => s.ActivePreset == "Aggressive");
    }

    [Fact]
    public void Null_presets_and_infinite_values_are_rejected()
    {
        using var ctl = Create();
        ctl.UpdateConfig(s => s.CustomPresets.Add(new PresetData { Name = "Keep", TargetDb = -18 }));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["customPresets"] = null })));
        var inf = JsonNode.Parse("[{\"name\":\"Big\",\"targetDb\":1e39}]");
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["customPresets"] = inf })));
        Assert.Single(ctl.Config.CustomPresets);
    }

    [Fact]
    public void An_old_invalid_preset_does_not_block_new_ones()
    {
        var name = new string('x', 60);   // longer than today's 40-character limit
        using var ctl = Create(new Settings { DuckEnabled = false, CustomPresets = { new PresetData { Name = name } } });
        ctl.UpdateConfig(s => s.CustomPresets.Add(new PresetData { Name = "New" }));
        Assert.Equal(2, ctl.Config.CustomPresets.Count);
        ctl.UpdateConfig(s => s.CustomPresets.RemoveAll(p => p.Name == "New"));
        Assert.Single(ctl.Config.CustomPresets);
    }

    [Fact]
    public void A_custom_preset_with_builtin_values_never_shows_the_builtin_name()
    {
        using var ctl = Create();
        var vatsim = Presets.Builtin("VATSIM")!.Value;
        ctl.UpdateConfig(s => s.CustomPresets.Add(new PresetData
        {
            Name = "Mine", TargetDb = vatsim.Target, CeilingDb = vatsim.Ceiling, ReleaseMs = vatsim.Release, LookaheadMs = vatsim.Lookahead,
        }));
        var seen = new List<ControllerStatus>();
        ctl.StatusChanged += seen.Add;
        ctl.ApplyPreset("Mine", custom: true);
        Assert.NotEmpty(seen);
        Assert.All(seen, s => Assert.Equal("Mine", s.ActivePreset));
    }

    [Fact]
    public void Nothing_starts_once_shutdown_began()
    {
        var ctl = Create();
        ctl.Dispose();
        Assert.ThrowsAny<Exception>(() => ctl.Start());
        Assert.ThrowsAny<Exception>(() => ctl.UpdateConfig(s => s.Pan = 0.2f));
    }

    [Fact]
    public void Switching_auto_start_on_while_vpilot_runs_tries_to_start()
    {
        (new Settings { DuckEnabled = false }).Save(SettingsPath);
        using var ctl = new PilotEarsController(SettingsPath, vpilotProbe: () => true, autoStart: _autoStart);
        Thread.Sleep(2500);                       // vPilot seen, option off: nothing happens
        Assert.Null(ctl.Status.LastError);
        ctl.UpdateConfig(s => s.AutoEngageOnVPilot = true);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (ctl.Status.LastError is null && sw.ElapsedMilliseconds < 5000) Thread.Sleep(50);
        Assert.Equal(ErrorCodes.NoDevices, ctl.Status.LastError?.Code);   // it tried (no devices chosen)
        Assert.True(ctl.Status.VPilotDetected);
    }

    [Fact]
    public void Start_with_windows_is_switched_through_setConfig_and_never_saved_to_the_file()
    {
        using var ctl = Create();
        var seen = new List<object?>();
        ctl.ConfigChanged += (_, src) => seen.Add(src);

        ctl.SetConfig(new JsonObject { ["StartWithWindows"] = true, ["pan"] = 0.25 }, "pipe");
        Assert.True(_autoStart.IsEnabled);
        Assert.True(ctl.StartWithWindows);
        Assert.Equal(0.25f, ctl.Config.Pan);
        Assert.Equal(new object?[] { "pipe" }, seen);
        Assert.DoesNotContain("startWithWindows", File.ReadAllText(SettingsPath), StringComparison.OrdinalIgnoreCase);

        int writes = _autoStart.Writes;
        ctl.SetConfig(new JsonObject { ["startWithWindows"] = true });   // already on: no write
        Assert.Equal(writes, _autoStart.Writes);
        ctl.SetStartWithWindows(false);
        Assert.False(_autoStart.IsEnabled);
    }

    [Fact]
    public void A_refused_start_with_windows_patch_changes_nothing()
    {
        using var ctl = Create();
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["startWithWindows"] = "yes" })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["startWithWindows"] = null })));
        // another field is invalid: the autostart entry is not touched either
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["startWithWindows"] = true, ["pan"] = 5 })));
        Assert.Equal(0, _autoStart.Writes);

        // Windows refuses: the other fields stay as they were
        _autoStart.Refuse = true;
        Assert.Equal(ErrorCodes.Internal, Code(() => ctl.SetConfig(new JsonObject { ["startWithWindows"] = true, ["pan"] = 0.5 })));
        Assert.False(ctl.StartWithWindows);
        Assert.Equal(0f, ctl.Config.Pan);
    }

    [Fact]
    public async Task Test_tone_needs_a_saved_output_device()
    {
        using (var ctl = Create())
            Assert.Equal(ErrorCodes.NoDevices, (await Assert.ThrowsAsync<ControllerException>(ctl.PlayTestToneAsync)).Code);
        using (var ctl = Create(new Settings { DuckEnabled = false, OutputDeviceId = "gone" }))
            Assert.Equal(ErrorCodes.DeviceNotFound, (await Assert.ThrowsAsync<ControllerException>(ctl.PlayTestToneAsync)).Code);
    }

    [Fact]
    public void Bypass_stays_off_while_the_engine_is_off()
    {
        using var ctl = Create();
        ctl.Bypass = true;
        Assert.False(ctl.Bypass);
        Assert.False(ctl.Status.Bypass);
    }

    [Fact]
    public void Calls_from_many_threads_at_once_stay_consistent()
    {
        using var ctl = Create();
        var errors = 0;
        Parallel.For(0, 8, t =>
        {
            for (int i = 0; i < 100; i++)
            {
                try
                {
                    if (i % 10 == 0) ctl.ApplyPreset(Presets.BuiltinNames[(t + i) % 4]);
                    else ctl.UpdateConfig(s => s.Pan = (float)Math.Round(Math.Sin(t + i), 2));
                    _ = ctl.Status;
                    _ = ctl.GetDevices().Count;
                }
                catch { Interlocked.Increment(ref errors); }
            }
        });
        Assert.Equal(0, errors);
        Assert.InRange(ctl.Config.Pan, -1f, 1f);
    }
}

/// <summary>The named pipe exactly as AeroACARS uses it (own pipe name per test).</summary>
public class PipeServerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pilotears-pipe-" + Guid.NewGuid().ToString("N"));
    private readonly string _pipeName = "PilotEars.test." + Guid.NewGuid().ToString("N");
    private readonly FakeAutoStart _autoStart = new();
    private readonly PilotEarsController _ctl;
    private readonly PipeServer _server;

    public PipeServerTests()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        new Settings { DuckEnabled = false }.Save(path);
        _ctl = new PilotEarsController(path, vpilotProbe: () => false, autoStart: _autoStart);
        _server = new PipeServer(_ctl, "test", _pipeName);
        _server.Start();
    }

    public void Dispose()
    {
        _server.Dispose();
        _ctl.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class TestClient : IDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private readonly List<JsonObject> _events = new();
        private readonly Dictionary<string, TaskCompletionSource<JsonObject>> _waiting = new();
        private readonly Task _loop;
        private int _id;

        public TestClient(string name)
        {
            _pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            _pipe.Connect(5000);
            _reader = new StreamReader(_pipe, new UTF8Encoding(false));
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (await _reader.ReadLineAsync() is { } line)
                    {
                        var msg = JsonNode.Parse(line)!.AsObject();
                        TaskCompletionSource<JsonObject>? tcs = null;
                        lock (_waiting)
                        {
                            if (msg["event"] is not null) _events.Add(msg);
                            else _waiting.Remove(msg["id"]?.ToJsonString() ?? "null", out tcs);
                        }
                        tcs?.TrySetResult(msg);
                    }
                }
                catch { }
            });
        }

        public Task<JsonObject> SendRaw(string line, string idKey)
        {
            var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_waiting) _waiting[idKey] = tcs;
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            lock (_pipe) { _pipe.Write(bytes); _pipe.Flush(); }
            return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public Task<JsonObject> Call(string cmd, JsonObject? args = null)
        {
            int id = Interlocked.Increment(ref _id);
            var req = new JsonObject { ["id"] = id, ["cmd"] = cmd };
            if (args is not null) req["args"] = args;
            return SendRaw(req.ToJsonString(), id.ToString());
        }

        public async Task<JsonObject> WaitForEvent(string name, Func<JsonObject, bool> match)
        {
            for (int i = 0; i < 100; i++)
            {
                lock (_waiting)
                {
                    var hit = _events.FirstOrDefault(e => e["event"]!.GetValue<string>() == name && match(e["data"]!.AsObject()));
                    if (hit is not null) return hit;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException($"no '{name}' event");
        }

        public void Dispose() => _pipe.Dispose();
    }

    private static string? ErrorCode(JsonObject reply) => reply["error"]?["code"]?.GetValue<string>();

    [Fact]
    public async Task Hello_reports_the_api_version()
    {
        using var c = new TestClient(_pipeName);
        var r = await c.Call("hello", new JsonObject { ["client"] = "test" });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal(1, r["result"]!["api"]!.GetValue<int>());
        Assert.Equal("test", r["result"]!["appVersion"]!.GetValue<string>());
    }

    [Fact]
    public async Task Update_is_reported_and_showWindow_with_update_installs_it_after_the_reply()
    {
        int shown = 0, applied = 0;
        _server.ShowWindowRequested += () => Interlocked.Increment(ref shown);
        _server.ApplyUpdateRequested += () => Interlocked.Increment(ref applied);
        using var c = new TestClient(_pipeName);

        // nothing ready: no update, update:true just shows the window
        var d = (await c.Call("getStatus"))["result"]!["details"]!.AsObject();
        Assert.True(d.ContainsKey("update"));
        Assert.Null(d["update"]);
        var r = (await c.Call("showWindow", new JsonObject { ["update"] = true }))["result"]!;
        Assert.False(r["updating"]!.GetValue<bool>());
        Assert.Equal(1, shown);
        Assert.Equal(0, applied);

        // an update is downloaded and ready
        _server.PendingUpdateVersion = () => "2.0.7";
        var u = (await c.Call("getStatus"))["result"]!["details"]!["update"]!;
        Assert.Equal("2.0.7", u["version"]!.GetValue<string>());
        // a plain showWindow (older AeroACARS) still only shows the window
        Assert.False((await c.Call("showWindow"))["result"]!["updating"]!.GetValue<bool>());
        Assert.Equal(2, shown);
        Assert.Equal(0, applied);
        // update:true installs it, but only after the answer went out
        var r2 = await c.Call("showWindow", new JsonObject { ["update"] = true });
        Assert.True(r2["result"]!["updating"]!.GetValue<bool>());
        for (int i = 0; i < 100 && Volatile.Read(ref applied) == 0; i++) await Task.Delay(20);
        Assert.Equal(1, applied);
        Assert.Equal(2, shown);
    }

    [Fact]
    public async Task GetStatus_carries_details_but_status_events_do_not()
    {
        using var c = new TestClient(_pipeName);
        var r = (await c.Call("getStatus"))["result"]!.AsObject();
        var d = r["details"]!.AsObject();
        Assert.False(d["discord"]!["found"]!.GetValue<bool>());
        Assert.Equal(0, d["discord"]!["sessions"]!.GetValue<int>());
        Assert.False(d["sourceSignal"]!.GetValue<bool>());
        Assert.Equal(-120, d["sourcePeakDb"]!.GetValue<double>());
        Assert.True(d.ContainsKey("engine"));
        Assert.Null(d["engine"]);   // audio off
        var ptt = d["ptt"]!.AsObject();                     // 2.0.4
        Assert.Null(ptt["binding"]);
        Assert.False(ptt["pressed"]!.GetValue<bool>());
        Assert.False(ptt["capturing"]!.GetValue<bool>());
        await c.Call("setConfig", new JsonObject { ["pttBinding"] = "capture" });
        var p2 = (await c.Call("getStatus"))["result"]!["details"]!["ptt"]!;
        Assert.True(p2["capturing"]!.GetValue<bool>());
        _ctl.CancelPttCapture();
        await c.Call("setConfig", new JsonObject { ["pttBinding"] = "mouse:5" });
        var p3 = (await c.Call("getStatus"))["result"]!["details"]!["ptt"]!;
        Assert.Equal("mouse", p3["kind"]!.GetValue<string>());
        Assert.Equal(5, p3["code"]!.GetValue<int>());
        var cfg = (await c.Call("getConfig"))["result"]!.AsObject();
        Assert.Equal("mouse:5", cfg["pttBinding"]!.GetValue<string>());
        Assert.False(cfg.ContainsKey("pttDeviceName"));      // internal

        await c.Call("applyPreset", new JsonObject { ["name"] = "Aggressive" });
        var ev = await c.WaitForEvent("status", e => e["preset"]?.GetValue<string>() == "Aggressive");
        Assert.False(ev["data"]!.AsObject().ContainsKey("details"));
    }

    [Fact]
    public async Task Two_clients_see_each_others_changes()
    {
        using var a = new TestClient(_pipeName);
        using var b = new TestClient(_pipeName);
        Assert.True((await a.Call("hello"))["ok"]!.GetValue<bool>());
        Assert.True((await b.Call("hello"))["ok"]!.GetValue<bool>());

        var r = await a.Call("applyPreset", new JsonObject { ["name"] = "Aggressive" });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal(-12, r["result"]!["normalizerTargetDb"]!.GetValue<double>());

        // B never asked — it still learns about the change
        await b.WaitForEvent("status", d => d["preset"]?.GetValue<string>() == "Aggressive");
        var cfg = await b.Call("getConfig");
        Assert.Equal(-12, cfg["result"]!["normalizerTargetDb"]!.GetValue<double>());
    }

    [Fact]
    public async Task Bad_input_gets_fixed_error_codes()
    {
        using var c = new TestClient(_pipeName);
        Assert.Equal(ErrorCodes.BadRequest, ErrorCode(await c.SendRaw("this is not json", "null")));
        Assert.Equal(ErrorCodes.BadRequest, ErrorCode(await c.SendRaw("{\"id\":\"x\"}", "\"x\"")));
        Assert.Equal(ErrorCodes.UnknownCommand, ErrorCode(await c.Call("fly")));
        Assert.Equal(ErrorCodes.InvalidValue, ErrorCode(await c.Call("setConfig", new JsonObject { ["normalizerTargetDb"] = 5 })));
        Assert.Equal(ErrorCodes.InvalidValue, ErrorCode(await c.Call("subscribeMeters", new JsonObject { ["hz"] = 99 })));
        Assert.Equal(ErrorCodes.PresetNotFound, ErrorCode(await c.Call("applyPreset", new JsonObject { ["name"] = "Nope" })));
        Assert.Equal(ErrorCodes.NoDevices, ErrorCode(await c.Call("start")));
        // the connection survives all of it
        Assert.True((await c.Call("getStatus"))["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Status_devices_presets_have_the_documented_shape()
    {
        using var c = new TestClient(_pipeName);
        var status = (await c.Call("getStatus"))["result"]!.AsObject();
        foreach (var key in new[] { "running", "state", "bypass", "inputDeviceId", "outputDeviceId", "vpilotDetected", "duckingActive", "lastError" })
            Assert.True(status.ContainsKey(key), key);
        Assert.Equal("off", status["state"]!.GetValue<string>());

        var devices = (await c.Call("getDevices"))["result"]!["render"]!.AsArray();
        Assert.All(devices, d => { Assert.NotNull(d!["id"]); Assert.NotNull(d["name"]); Assert.NotNull(d["isDefault"]); });

        var presets = (await c.Call("listPresets"))["result"]!.AsArray();
        Assert.Contains(presets, p => p!["name"]!.GetValue<string>() == "VATSIM" && p["builtIn"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Shutdown_answers_first_then_signals()
    {
        var signalled = new TaskCompletionSource();
        _server.ShutdownRequested += () => signalled.TrySetResult();
        using var c = new TestClient(_pipeName);
        var r = await c.Call("shutdown");
        Assert.True(r["ok"]!.GetValue<bool>());
        await signalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Requests_of_one_client_run_in_the_order_sent()
    {
        using var c = new TestClient(_pipeName);
        // several requests in one write, without waiting for answers
        var batch = string.Join("\n", Enumerable.Range(1, 20).Select(i =>
            new JsonObject { ["id"] = i, ["cmd"] = "setConfig", ["args"] = new JsonObject { ["pan"] = i / 100.0 } }.ToJsonString()))
            + "\n" + new JsonObject { ["id"] = 99, ["cmd"] = "getConfig" }.ToJsonString();
        var reply = await c.SendRaw(batch, "99");
        Assert.Equal(0.2, reply["result"]!["pan"]!.GetValue<double>(), 3);
    }

    [Fact]
    public async Task An_oversized_request_is_refused_and_the_server_survives()
    {
        using (var c = new TestClient(_pipeName))
        {
            var huge = new string('a', PipeServer.MaxLineBytes + 10);
            var reply = await c.SendRaw(huge, "null");
            Assert.Equal(ErrorCodes.BadRequest, ErrorCode(reply));
        }
        using var d = new TestClient(_pipeName);
        Assert.True((await d.Call("getStatus"))["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_second_server_never_takes_over_an_existing_pipe()
    {
        var dir = Path.Combine(_dir, "other");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        new Settings { DuckEnabled = false, NormalizerTargetDb = -25 }.Save(path);
        using var otherCtl = new PilotEarsController(path, vpilotProbe: () => false, autoStart: new FakeAutoStart());
        using var intruder = new PipeServer(otherCtl, "intruder", _pipeName);
        intruder.Start();
        await Task.Delay(300);
        for (int i = 0; i < 6; i++)
        {
            using var c = new TestClient(_pipeName);
            var r = await c.Call("hello");
            Assert.Equal("test", r["result"]!["appVersion"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Config_carries_start_with_windows_and_sets_it()
    {
        using var c = new TestClient(_pipeName);
        var cfg = await c.Call("getConfig");
        Assert.False(cfg["result"]!["startWithWindows"]!.GetValue<bool>());
        Assert.False(cfg["result"]!.AsObject().ContainsKey("vatsimDelayMigrated"));   // internal, not API

        var set = await c.Call("setConfig", new JsonObject { ["startWithWindows"] = true });
        Assert.True(set["ok"]!.GetValue<bool>());
        Assert.True(set["result"]!["startWithWindows"]!.GetValue<bool>());
        Assert.True(_autoStart.IsEnabled);

        var preset = await c.Call("applyPreset", new JsonObject { ["name"] = "VATSIM" });
        Assert.True(preset["result"]!["startWithWindows"]!.GetValue<bool>());

        var bad = await c.Call("setConfig", new JsonObject { ["startWithWindows"] = 1 });
        Assert.Equal(ErrorCodes.InvalidValue, ErrorCode(bad));
    }

    [Fact]
    public async Task SetBypass_checks_its_argument_and_stays_off_while_stopped()
    {
        using var c = new TestClient(_pipeName);
        Assert.Equal(ErrorCodes.InvalidValue, ErrorCode(await c.Call("setBypass")));
        Assert.Equal(ErrorCodes.InvalidValue, ErrorCode(await c.Call("setBypass", new JsonObject { ["on"] = "true" })));
        var r = await c.Call("setBypass", new JsonObject { ["on"] = true });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.False(r["result"]!["bypass"]!.GetValue<bool>());   // engine off: nothing to compare
    }

    [Fact]
    public async Task PlayTestTone_without_output_device_says_no_devices()
    {
        using var c = new TestClient(_pipeName);
        Assert.Equal(ErrorCodes.NoDevices, ErrorCode(await c.Call("playTestTone")));
    }

    [Fact]
    public async Task Many_clients_at_once()
    {
        var clients = Enumerable.Range(0, 4).Select(_ => new TestClient(_pipeName)).ToList();
        try
        {
            var replies = await Task.WhenAll(clients.Select(c => c.Call("getStatus")));
            Assert.All(replies, r => Assert.True(r["ok"]!.GetValue<bool>()));
        }
        finally { clients.ForEach(c => c.Dispose()); }
    }
}

public class VatsimClientsTests
{
    [Theory]
    [InlineData("vPilot")] [InlineData("xPilot")] [InlineData("swiftguistd")] [InlineData("swiftcore")]
    [InlineData("TrackAudio")] [InlineData("trackaudio")] [InlineData("AudioForVATSIM")]
    [InlineData("VectorAudio")] [InlineData("vector_audio")] [InlineData("vatSys")]
    [InlineData("CRC")] [InlineData("vacs")] [InlineData("vacs-client")]
    public void Recognizes_pilot_and_controller_clients(string name) => Assert.True(VatsimClients.IsVatsimClient(name));

    [Theory]
    [InlineData("")] [InlineData("Discord")] [InlineData("EuroScope")] [InlineData("CrcService")]
    [InlineData("vacuum")] [InlineData("explorer")] [InlineData("PilotEars")]
    public void Ignores_other_programs(string name) => Assert.False(VatsimClients.IsVatsimClient(name));

    [Theory]
    [InlineData(@"C:\Tools\My Radio.exe", "My Radio")] [InlineData("MyRadio.EXE", "MyRadio")]
    [InlineData(@"""D:\x\Radio.exe""", "Radio")] [InlineData("Radio", "Radio")] [InlineData("", "")]
    public void Normalizes_an_exe_path_to_the_process_name(string input, string expected) =>
        Assert.Equal(expected, VatsimClients.NormalizeProgram(input));

    [Fact]
    public void Programs_the_user_added_count_too()
    {
        var extra = new[] { "MyRadio" };
        Assert.True(VatsimClients.IsVatsimClient("myradio", extra));
        Assert.False(VatsimClients.IsVatsimClient("MyRadioHelper", extra));   // exact, not prefix
    }
}

public class ExtraClientProgramsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pilotears-extra-" + Guid.NewGuid().ToString("N"));
    public ExtraClientProgramsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private PilotEarsController Create()
    {
        var path = Path.Combine(_dir, "settings.json");
        new Settings { DuckEnabled = false }.Save(path);
        return new PilotEarsController(path, vpilotProbe: () => false, autoStart: new FakeAutoStart());
    }

    private static string Code(Action a) => Assert.Throws<ControllerException>(a).Code;

    [Fact]
    public void Can_be_set_over_the_pipe_form_and_is_checked()
    {
        using var ctl = Create();
        ctl.SetConfig(new JsonObject { ["extraClientPrograms"] = new JsonArray("MyRadio", "Other Tool") });
        Assert.Equal(new[] { "MyRadio", "Other Tool" }, ctl.Config.ExtraClientPrograms);

        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["extraClientPrograms"] = null })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["extraClientPrograms"] = new JsonArray("MyRadio.exe") })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["extraClientPrograms"] = new JsonArray(@"C:\x\a") })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["extraClientPrograms"] = new JsonArray("A", "a") })));
        Assert.Equal(ErrorCodes.InvalidValue, Code(() => ctl.SetConfig(new JsonObject { ["extraClientPrograms"] = new JsonArray("") })));
        Assert.Equal(new[] { "MyRadio", "Other Tool" }, ctl.Config.ExtraClientPrograms);
    }

    [Fact]
    public void A_hand_edited_list_is_cleaned_on_load_and_stays_editable()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{ "DuckEnabled": false, "ExtraClientPrograms": ["MyRadio.exe", "myradio", "", null, "C:\\x\\Tool.exe", "bad|name"] }""");
        using var ctl = new PilotEarsController(path, vpilotProbe: () => false, autoStart: new FakeAutoStart());
        Assert.Equal(new[] { "MyRadio", "Tool" }, ctl.Config.ExtraClientPrograms);
        ctl.UpdateConfig(s => s.ExtraClientPrograms.Add("Third"));   // not blocked by old entries
        Assert.Equal(3, ctl.Config.ExtraClientPrograms.Count);
    }
}
