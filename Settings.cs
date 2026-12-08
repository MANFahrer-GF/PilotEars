using System.IO;
using System.Text.Json;

namespace PilotEars;

public sealed class Settings
{
    public string? InputDeviceId { get; set; }
    public string? OutputDeviceId { get; set; }
    public int LatencyMs { get; set; } = 30;
    public float NormalizerTargetDb { get; set; } = -18f;
    public float LimiterCeilingDb { get; set; } = -1f;
    public float LimiterReleaseMs { get; set; } = 50f;
    public float LimiterLookaheadMs { get; set; } = 5f;
    public float Pan { get; set; } = 0f;

    public bool DuckEnabled { get; set; } = true;
    public float DuckAmount { get; set; } = 0.5f;
    public float DuckThreshold { get; set; } = 0.02f;
    public int DuckAttackMs { get; set; } = 30;
    public int DuckReleaseMs { get; set; } = 400;

    public string Language { get; set; } = "EN";

    // Device where Discord plays — used to identify which session/device to
    // duck when radio audio is active. Never mixed into PilotEars's output.
    public string? DiscordSourceDeviceId { get; set; }

    public List<PresetData> CustomPresets { get; set; } = new();

    // Auto-engage the audio engine when vPilot.exe or xPilot.exe is detected.
    public bool AutoEngageOnVPilot { get; set; } = false;

    // Minimize to system tray instead of taskbar.
    public bool MinimizeToTray { get; set; } = false;

    // Start the app already minimized (useful with AutoStartWithWindows).
    public bool StartMinimized { get; set; } = false;

    // Small strip instead of the full window; optionally always on top.
    public bool CompactMode { get; set; } = false;
    public bool CompactTopmost { get; set; } = true;

    // PILOTEARS_SETTINGS points to another file: test runs never touch real settings.
    public static string FilePath { get; set; } =
        Environment.GetEnvironmentVariable("PILOTEARS_SETTINGS") is { Length: > 0 } custom ? custom :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "PilotEars", "settings.json");

    private static string BackupPath => FilePath + ".bak";

    // Falls back to the last good copy if the file is missing or damaged, so a
    // crash or power cut during saving never costs the user their presets.
    public static Settings Load()
    {
        foreach (var path in new[] { FilePath, BackupPath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
                if (s is not null) return s;
            }
            catch { /* damaged — try the backup */ }
        }
        return new Settings();
    }

    // Atomic: write a temp file, then swap it in, keeping the previous file as .bak.
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(FilePath))
                File.Replace(tmp, FilePath, BackupPath, ignoreMetadataErrors: true);
            else
                File.Move(tmp, FilePath);
        }
        catch { }
    }
}
