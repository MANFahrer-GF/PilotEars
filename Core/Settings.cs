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

    // 2.0.4: also duck Discord while the radio push-to-talk key is held. Off by
    // default; 1.0 = Discord silent. Same attack/release as the radio ducking.
    public bool PttDuckEnabled { get; set; } = false;
    public float PttDuckAmount { get; set; } = 1f;
    // "key:<vk>", "mouse:<vk>" or "joy:<guid>:<button>" (see PttBinding); null = none.
    public string? PttBinding { get; set; }
    // Joystick name at the time it was assigned, shown while it is unplugged.
    public string? PttDeviceName { get; set; }

    public string Language { get; set; } = "EN";

    // Device where Discord plays — shown and metered first when Discord has a
    // session there. Discord is ducked on every device (2.0.5). Never mixed
    // into PilotEars's output.
    public string? DiscordSourceDeviceId { get; set; }

    public List<PresetData> CustomPresets { get; set; } = new();

    // Auto-engage the audio engine when a VATSIM pilot or controller voice client runs.
    public bool AutoEngageOnVPilot { get; set; } = false;

    // More programs that count as a VATSIM client for auto-engage (exe names without ".exe").
    public List<string> ExtraClientPrograms { get; set; } = new();

    // 2.0.2: the old VATSIM mode (≈ 320 ms delay) was moved to the new one once.
    // Set after that single check, so values a user picks later are never reset.
    public bool VatsimDelayMigrated { get; set; } = false;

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

    public static Settings Load() => Load(FilePath);

    // Falls back to the last good copy if the file is missing or damaged, so a
    // crash or power cut during saving never costs the user their presets.
    public static Settings Load(string filePath)
    {
        foreach (var path in new[] { filePath, filePath + ".bak" })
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

    public void Save() => Save(FilePath);

    // Atomic: write a temp file, then swap it in, keeping the previous file as .bak.
    public void Save(string filePath)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            var tmp = filePath + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(filePath))
            {
                try { File.Replace(tmp, filePath, filePath + ".bak", ignoreMetadataErrors: true); }
                catch (IOException)
                {
                    // .bak locked (antivirus, sync tool): still save, just without the backup
                    File.Copy(tmp, filePath, overwrite: true);
                    File.Delete(tmp);
                }
            }
            else
                File.Move(tmp, filePath);
        }
        catch { }
    }

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this))!;
}
