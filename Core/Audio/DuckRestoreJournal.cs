using System.IO;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace PilotEars.Audio;

// Crash safety for ducking. While Discord (or a whole device) is ducked, the
// original volumes are written to a small JSON file. A clean restore deletes
// it. If PilotEars is killed mid-duck (crash, power loss, task manager), the
// next start finds the file and puts everything back — Discord is never left
// quiet or a speakerphone left muted.
public static class DuckRestoreJournal
{
    public sealed class SessionEntry
    {
        public uint Pid { get; set; }
        public string? InstanceId { get; set; }
        public string? ProcessName { get; set; }
        public float Volume { get; set; }
        public bool TestMuted { get; set; }
    }

    public sealed class DeviceEntry
    {
        public string Id { get; set; } = "";
        public float Volume { get; set; }
        public bool WasMuted { get; set; }
    }

    public sealed class Data
    {
        public List<SessionEntry> Sessions { get; set; } = new();
        public List<DeviceEntry> Devices { get; set; } = new();
    }

    public static string FilePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "PilotEars", "duck-restore.json");

    public static void Write(Data data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* best effort */ }
    }

    public static void Delete()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
    }

    public static Data? Read()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath))
                : null;
        }
        catch { return null; }
    }

    /// <summary>Restores volumes left behind by a crashed session. Returns entries restored.</summary>
    public static int RestoreLeftovers()
    {
        var data = Read();
        if (data is null) return 0;
        int restored = 0;
        try
        {
            var enumerator = new MMDeviceEnumerator();
            foreach (var d in data.Devices)
            {
                try
                {
                    using var dev = enumerator.GetDevice(d.Id);
                    dev.AudioEndpointVolume.Mute = d.WasMuted;
                    dev.AudioEndpointVolume.MasterVolumeLevelScalar = d.Volume;
                    restored++;
                }
                catch { }
            }

            if (data.Sessions.Count > 0)
            {
                foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    try
                    {
                        var sessions = dev.AudioSessionManager.Sessions;
                        for (int i = 0; i < sessions.Count; i++)
                        {
                            try
                            {
                                var s = sessions[i];
                                uint pid = s.GetProcessID;
                                var name = DiscordDucker.GetSessionAppName(s, pid);
                                var key = DiscordDucker.SessionKey(s, pid);
                                var entry = data.Sessions.FirstOrDefault(e => e.InstanceId == key)
                                         ?? data.Sessions.FirstOrDefault(e => e.Pid == pid)
                                         ?? data.Sessions.FirstOrDefault(e =>
                                                e.ProcessName is not null && name is not null &&
                                                string.Equals(e.ProcessName, name, StringComparison.OrdinalIgnoreCase));
                                if (entry is null) continue;
                                if (entry.TestMuted) s.SimpleAudioVolume.Mute = false;   // never undo the user's own mute
                                s.SimpleAudioVolume.Volume = entry.Volume;
                                restored++;
                            }
                            catch { }
                        }
                    }
                    catch { }
                    finally { try { dev.Dispose(); } catch { } }
                }
            }
        }
        catch { }
        Delete();
        return restored;
    }
}
