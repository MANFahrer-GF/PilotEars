using System.IO;
using PilotEars.Audio;
using Xunit;

namespace PilotEars.Tests;

public class RobustnessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pilotears-test-" + Guid.NewGuid().ToString("N"));

    public RobustnessTests()
    {
        Directory.CreateDirectory(_dir);
        Settings.FilePath = Path.Combine(_dir, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Settings_round_trip_including_presets()
    {
        var s = new Settings { NormalizerTargetDb = -15f, Language = "DE" };
        s.CustomPresets.Add(new PresetData { Name = "Mein Preset", TargetDb = -16f });
        s.Save();

        var loaded = Settings.Load();
        Assert.Equal(-15f, loaded.NormalizerTargetDb);
        Assert.Equal("DE", loaded.Language);
        Assert.Equal("Mein Preset", Assert.Single(loaded.CustomPresets).Name);
        Assert.False(File.Exists(Settings.FilePath + ".tmp"));
    }

    [Fact]
    public void A_damaged_settings_file_falls_back_to_the_previous_save()
    {
        new Settings { NormalizerTargetDb = -20f }.Save();
        new Settings { NormalizerTargetDb = -12f }.Save();      // previous version → .bak
        File.WriteAllText(Settings.FilePath, "{ \"NormalizerTarg");   // power cut mid-write

        Assert.Equal(-20f, Settings.Load().NormalizerTargetDb);
    }

    [Fact]
    public void Missing_settings_give_defaults()
    {
        var s = Settings.Load();
        Assert.Equal(-18f, s.NormalizerTargetDb);
        Assert.True(s.DuckEnabled);
    }

    [Fact]
    public void Crash_journal_round_trips_and_is_deleted_after_replay()
    {
        DuckRestoreJournal.FilePath = Path.Combine(_dir, "duck-restore.json");
        var data = new DuckRestoreJournal.Data();
        // a session that no longer exists: replay must not throw and must clean up
        data.Sessions.Add(new DuckRestoreJournal.SessionEntry
        {
            Pid = 999_999, InstanceId = "gone|nowhere", ProcessName = "NoSuchProcessXyz", Volume = 0.7f, TestMuted = true,
        });
        DuckRestoreJournal.Write(data);

        var back = DuckRestoreJournal.Read();
        Assert.NotNull(back);
        var e = Assert.Single(back!.Sessions);
        Assert.Equal("gone|nowhere", e.InstanceId);
        Assert.True(e.TestMuted);
        Assert.Equal(0.7f, e.Volume);

        Assert.Equal(0, DuckRestoreJournal.RestoreLeftovers());
        Assert.False(File.Exists(DuckRestoreJournal.FilePath));
    }

    [Fact]
    public void Emergency_restore_without_running_duckers_is_harmless()
    {
        DuckRestoreJournal.FilePath = Path.Combine(_dir, "none.json");
        DiscordDucker.EmergencyRestoreAll();   // must not throw
    }
}
