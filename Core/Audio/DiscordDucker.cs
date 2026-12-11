using NAudio.CoreAudioApi;
using System.Diagnostics;

namespace PilotEars.Audio;

// Watches a trigger level (the radio input envelope) and lowers Discord's
// per-app volume — optionally the master volume of the device Discord plays
// on — while ATC is talking. Restores everything afterwards.
//
// Performance: the expensive part (enumerating every endpoint + session and
// resolving process names) runs at most once per second. The 20 ms tick only
// touches the cached Discord session volume controls.
public sealed class DiscordDucker : IDisposable
{
    private readonly Func<float> _triggerPeakProvider;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    // ── user-controlled ─────────────────────────────────────────────────
    public bool Enabled { get; set; } = true;
    public float TriggerThreshold { get; set; } = 0.02f;  // linear envelope, turn-ON
    public float DuckAmount { get; set; } = 0.5f;          // newVol = orig × (1 − duck × DuckAmount)
    public int AttackMs { get; set; } = 30;
    public int ReleaseMs { get; set; } = 400;
    public int PollMs { get; set; } = 20;
    public float HysteresisDb { get; set; } = 6f;
    public int MinHoldMs { get; set; } = 250;
    public int RescanIntervalMs { get; set; } = 1000;

    // 2.0.4: Discord also goes down while the radio push-to-talk key is held.
    // Own envelope (same attack/release); the stronger reduction wins.
    public bool PttEnabled { get; set; }
    public float PttDuckAmount { get; set; } = 1f;      // 1 = Discord silent
    public Func<bool>? PttPressedProvider { get; set; }

    // "Discord" also matches DiscordPTB / DiscordCanary / DiscordDevelopment.
    public string[] ProcessNameMatches { get; set; } = { "Discord", "Vesktop", "ArmCord", "WebCord", "Dorion" };
    public string[] ExtraMatches { get; set; } = Array.Empty<string>();

    // Only Discord's own app sessions are ever lowered, never a device's master
    // volume: up to 2.0.3 Discord on its own device also lowered (and at hard
    // ducking muted) that whole device, so MSFS and everything else playing
    // there went quiet too (Thomas 11.12.2026: "nur Discord"). Old crash
    // journals with device entries are still restored (DuckRestoreJournal).

    // ── diagnostics / UI ────────────────────────────────────────────────
    public string LastSeenProcessNames { get; private set; } = "";
    public float? LastDiscordOriginalVolume { get; private set; }
    public float? LastDiscordAppliedVolume { get; private set; }
    public string LastDiscordDeviceNames { get; private set; } = "";
    public float LastDiscordPeak { get; private set; }
    public string? LastDiscordDeviceId { get; set; }

    /// <summary>
    /// The device the USER picked for Discord, or null for automatic. It only
    /// picks the device shown and metered as "Discord's"; ducking always covers
    /// Discord's sessions on every device. Since 2.0.4 only Discord's own sessions
    /// are lowered, so a device restriction only missed Discord: Thomas' Discord
    /// voice moved to his Jabra speakerphone while "Find" had pinned the Realtek
    /// speakers, and nothing got quieter (11.12.2026).
    /// </summary>
    public string? PinnedDeviceId { get; set; }
    public int LastDiscordSessionCount { get; private set; }
    public bool IsCurrentlyDucking { get; private set; }
    public float CurrentDuckAmount { get; private set; }
    /// <summary>Reduction applied right now, 0…1 (radio or push-to-talk, the stronger one).</summary>
    public float CurrentReduction { get; private set; }
    public bool PttHeld { get; private set; }
    public bool IsRunning => _loopTask is not null;

    private DateTime _forceUntilUtc = DateTime.MinValue;
    private volatile bool _inForceTest;

    private readonly DuckVolumeTracker<string> _sessionVolumes = new();
    private readonly HashSet<string> _testMuted = new();
    private bool _journalWritten;

    private sealed class CachedSession
    {
        public required uint Pid;
        public required string Key;   // session instance id: one process can own several sessions
        public required string? Name;
        public required AudioSessionControl Control;
        public required string DeviceId;
    }

    private readonly List<CachedSession> _cache = new();
    private DateTime _lastScanUtc = DateTime.MinValue;
    private bool _rescanRequested = true;
    private readonly object _scanLock = new();

    public DiscordDucker(Func<float> triggerPeakProvider)
    {
        _triggerPeakProvider = triggerPeakProvider;
    }

    // ── fast UI meter (UI thread only) ──────────────────────────────────
    private static readonly MMDeviceEnumerator _peakEnum = new();
    private MMDevice? _peakDevice;
    private string? _peakDeviceId;

    public float ReadDiscordPeakFast()
    {
        var id = LastDiscordDeviceId;
        if (string.IsNullOrEmpty(id)) return 0f;
        try
        {
            if (_peakDevice is null || _peakDeviceId != id)
            {
                _peakDevice?.Dispose();
                _peakDevice = _peakEnum.GetDevice(id);
                _peakDeviceId = id;
            }
            return _peakDevice.AudioMeterInformation.MasterPeakValue;
        }
        catch
        {
            try { _peakDevice?.Dispose(); } catch { }
            _peakDevice = null;
            return 0f;
        }
    }

    // ── lifecycle ───────────────────────────────────────────────────────

    public async Task<int> ForceDuckAsync(int ms)
    {
        bool startedForTest = _loopTask is null;
        if (startedForTest) Start();
        _forceUntilUtc = DateTime.UtcNow.AddMilliseconds(ms);

        int maxFound = 0, waited = 0;
        const int step = 100;
        while (waited < ms)
        {
            await Task.Delay(Math.Min(step, ms - waited));
            maxFound = Math.Max(maxFound, LastDiscordSessionCount);
            waited += step;
        }

        if (startedForTest)
        {
            await Task.Delay(Math.Max(ReleaseMs, 200));
            Stop();
        }
        return maxFound;
    }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loopTask = Task.Run(() => Loop(ct));
        Live[this] = 0;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _loopTask?.Wait(1000); } catch { }
        _cts?.Dispose();
        _cts = null;
        _loopTask = null;
        Live.TryRemove(this, out _);
        RestoreAll();
        CurrentDuckAmount = 0f;
        IsCurrentlyDucking = false;
    }

    public void Dispose() => Stop();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<DiscordDucker, byte> Live = new();

    /// <summary>
    /// Last-chance restore for crash handlers and process exit: stops every
    /// running ducker (its loop puts volumes back on exit), then replays the
    /// crash journal for anything that could not be restored that way.
    /// Never throws, and never blocks for more than about a second.
    /// </summary>
    public static void EmergencyRestoreAll()
    {
        foreach (var d in Live.Keys)
        {
            try { d._cts?.Cancel(); d._loopTask?.Wait(500); } catch { }
            Live.TryRemove(d, out _);
        }
        try { DuckRestoreJournal.RestoreLeftovers(); } catch { }
    }

    /// <summary>One enumeration pass without changing any volume (Auto button).</summary>
    public void ScanOnce(bool ignoreLock = false)
    {
        try
        {
            lock (_scanLock) Rescan(new MMDeviceEnumerator(), ignoreLock);
        }
        catch { }
    }

    public async Task<bool> ScanWithRetryAsync(int attempts = 4, int delayMs = 150)
    {
        for (int i = 0; i < attempts; i++)
        {
            await Task.Run(() => ScanOnce(ignoreLock: true));
            if (LastDiscordSessionCount > 0) return true;
            if (i < attempts - 1) await Task.Delay(delayMs);
        }
        return false;
    }

    // ── loop ────────────────────────────────────────────────────────────

    private void Loop(CancellationToken ct)
    {
        float currentDuck = 0f;
        float pttDuck = 0f;
        bool wasDucking = false;
        DateTime holdUntilUtc = DateTime.MinValue;
        var enumerator = new MMDeviceEnumerator();
        var tickClock = System.Diagnostics.Stopwatch.StartNew();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var level = _triggerPeakProvider();
                bool forced = now < _forceUntilUtc;
                _inForceTest = forced;

                bool shouldDuck;
                if (forced) shouldDuck = true;
                else if (!Enabled) shouldDuck = false;
                else if (wasDucking)
                {
                    var offThresh = TriggerThreshold * MathF.Pow(10f, -HysteresisDb / 20f);
                    shouldDuck = now < holdUntilUtc || level > offThresh;
                }
                else
                {
                    shouldDuck = level > TriggerThreshold;
                    if (shouldDuck) holdUntilUtc = now.AddMilliseconds(MinHoldMs);
                }
                wasDucking = shouldDuck;

                bool ptt = false;
                if (PttEnabled && PttPressedProvider is { } pressed)
                {
                    try { ptt = pressed(); } catch { ptt = false; }
                }
                PttHeld = ptt;

                float target = shouldDuck ? 1f : 0f;
                // One-pole envelope on MEASURED time: Windows timers tick at about 31 ms,
                // not 20 ms, which used to make attack and release 1.5× slower than set.
                float dtMs = (float)Math.Clamp(tickClock.Elapsed.TotalMilliseconds, 1, 200);
                tickClock.Restart();
                currentDuck = Envelope(currentDuck, target, dtMs, AttackMs, ReleaseMs);
                pttDuck = Envelope(pttDuck, ptt ? 1f : 0f, dtMs, AttackMs, ReleaseMs);
                float reduction = Reduction(currentDuck, DuckAmount, pttDuck, PttEnabled ? PttDuckAmount : 0f);
                CurrentDuckAmount = currentDuck;
                CurrentReduction = reduction;
                IsCurrentlyDucking = currentDuck > 0.05f || pttDuck > 0.05f;

                lock (_scanLock)
                {
                    if (_rescanRequested || (now - _lastScanUtc).TotalMilliseconds >= RescanIntervalMs)
                        Rescan(enumerator, ignoreLock: false);
                    Apply(reduction, forceMute: forced && currentDuck > 0.3f);
                }
            }
            catch { /* per-tick races — retry next poll */ }

            try { Task.Delay(PollMs, ct).Wait(ct); } catch { }
        }

        lock (_scanLock) RestoreAllLocked();
        CurrentDuckAmount = 0f;
        CurrentReduction = 0f;
        PttHeld = false;
    }

    // ── enumeration (≤ 1×/s) ────────────────────────────────────────────

    private void Rescan(MMDeviceEnumerator enumerator, bool ignoreLock)
    {
        _rescanRequested = false;
        _lastScanUtc = DateTime.UtcNow;

        var seen = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var fresh = new List<CachedSession>();
        string? bestDevId = null, bestDevName = null;     // loudest Discord device
        string? pinDevId = null, pinDevName = null;       // the picked device, if Discord plays there
        var devicePeaks = new Dictionary<string, float>(StringComparer.Ordinal);   // name → loudest Discord session
        float bestPeak = 0f;

        var lockedId = PinnedDeviceId;
        bool isLocked = !ignoreLock && !string.IsNullOrEmpty(lockedId);

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            try
            {
                string devId = device.ID;
                bool pickedDevice = isLocked && string.Equals(devId, lockedId, StringComparison.OrdinalIgnoreCase);

                var sessions = device.AudioSessionManager.Sessions;
                if (sessions is null) continue;
                for (int i = 0; i < sessions.Count; i++)
                {
                    AudioSessionControl? s = null;
                    bool keep = false;
                    try
                    {
                        s = sessions[i];
                        uint pid = s.GetProcessID;
                        if (pid == 0) continue;
                        var name = GetSessionAppName(s, pid);
                        if (name is not null) seen.Add(name);
                        if (!MatchesDuckList(name)) continue;

                        float peak = 0f;
                        try { peak = s.AudioMeterInformation.MasterPeakValue; } catch { }
                        string devName = "";
                        try { devName = device.FriendlyName; } catch { }
                        if (peak > bestPeak || bestDevId is null)
                        {
                            bestPeak = peak;
                            bestDevId = devId;
                            bestDevName = devName;
                        }
                        if (pickedDevice) { pinDevId = devId; pinDevName = devName; }
                        devicePeaks[devName] = Math.Max(peak, devicePeaks.GetValueOrDefault(devName));
                        fresh.Add(new CachedSession { Pid = pid, Key = SessionKey(s, pid), Name = name, Control = s, DeviceId = devId });
                        keep = true;
                    }
                    catch { }
                    finally { if (!keep) try { s?.Dispose(); } catch { } }
                }
            }
            catch { /* endpoint unreachable (sleeping BT, unplugged HDMI…) */ }
            finally { try { device.Dispose(); } catch { } }
        }

        // A session that leaves the list (app closed, device gone) gets
        // its original volume back first — it must never stay ducked.
        var freshKeys = new HashSet<string>(fresh.Select(f => f.Key));
        foreach (var old in _cache)
        {
            if (!freshKeys.Contains(old.Key)) RestoreSession(old);
            try { old.Control.Dispose(); } catch { }
        }
        _cache.Clear();
        _cache.AddRange(fresh);

        LastDiscordSessionCount = fresh.Count;
        LastSeenProcessNames = string.Join(", ", seen);
        LastDiscordPeak = bestPeak;
        // The shown/metered device: the picked one while Discord plays there,
        // otherwise the loudest. ID, meter and the first name always agree.
        if (pinDevId is not null) { bestDevId = pinDevId; bestDevName = pinDevName; }
        if (bestDevId is not null) LastDiscordDeviceId = bestDevId;
        // Every device Discord plays on (all of them get ducked), the shown one
        // first, then by level: while nobody talks all levels are 0 and "Find"
        // picked the first device, so naming only that one looked like the wrong
        // device was found (Thomas 11.12.2026).
        if (fresh.Count > 0)
            LastDiscordDeviceNames = string.Join(", ", devicePeaks
                .Where(kv => kv.Key.Length > 0)
                .OrderByDescending(kv => kv.Key == bestDevName)
                .ThenByDescending(kv => kv.Value)
                .Select(kv => kv.Key));
    }

    // ── per tick (20 ms) ────────────────────────────────────────────────

    /// <summary>
    /// One-pole envelope on measured time. The exponential tail ends once it is
    /// inaudible (below 0.01): the volume then snaps back to the exact original.
    /// </summary>
    internal static float Envelope(float current, float target, float dtMs, int attackMs, int releaseMs)
    {
        float tau = Math.Max(1, target > current ? attackMs : releaseMs);
        current += (target - current) * (1f - MathF.Exp(-dtMs / tau));
        if (target <= 0f && current < 0.01f) current = 0f;
        return current;
    }

    /// <summary>How much quieter Discord is: the stronger of radio ducking and push-to-talk ducking.</summary>
    internal static float Reduction(float radioEnvelope, float radioAmount, float pttEnvelope, float pttAmount) =>
        Math.Clamp(Math.Max(radioEnvelope * radioAmount, pttEnvelope * pttAmount), 0f, 1f);

    // reduction: newVol = orig × (1 − reduction)
    private void Apply(float duck, bool forceMute)
    {
        bool anyWrite = false;

        foreach (var cs in _cache)
        {
            try
            {
                var sav = cs.Control.SimpleAudioVolume;
                if (forceMute)
                {
                    // Test button: a hard mute is unmistakable in the Windows mixer.
                    if (!sav.Mute) { sav.Mute = true; _testMuted.Add(cs.Key); anyWrite = true; }
                    _sessionVolumes.Update(cs.Key, sav.Volume, 0f, 0f);
                }
                else
                {
                    // Only undo a mute WE set — never override the user's own mute.
                    if (_testMuted.Remove(cs.Key) && sav.Mute) sav.Mute = false;
                    var write = _sessionVolumes.Update(cs.Key, sav.Volume, duck, 1f);
                    if (write is float v) { sav.Volume = v; anyWrite = true; }
                }

                if (_sessionVolumes.TryGetOriginal(cs.Key, out var orig)) LastDiscordOriginalVolume = orig;
                LastDiscordAppliedVolume = sav.Mute ? 0f : sav.Volume;
            }
            catch
            {
                _rescanRequested = true;  // session vanished — rebuild next tick
            }
        }

        // crash-safety journal: written when a duck begins, removed at idle
        if (anyWrite && duck >= DuckVolumeTracker<uint>.IdleThreshold && !_journalWritten)
        {
            WriteJournal();
            _journalWritten = true;
        }
        else if (_journalWritten && duck < DuckVolumeTracker<uint>.IdleThreshold &&
                 !_sessionVolumes.HasPendingDuck)
        {
            DuckRestoreJournal.Delete();
            _journalWritten = false;
        }
    }

    private void WriteJournal()
    {
        var data = new DuckRestoreJournal.Data();
        foreach (var cs in _cache)
            if (_sessionVolumes.TryGetOriginal(cs.Key, out var v))
                data.Sessions.Add(new DuckRestoreJournal.SessionEntry { Pid = cs.Pid, InstanceId = cs.Key, ProcessName = cs.Name, Volume = v, TestMuted = _testMuted.Contains(cs.Key) });
        DuckRestoreJournal.Write(data);
    }

    // ── restore ─────────────────────────────────────────────────────────

    private void RestoreSession(CachedSession cs)
    {
        try
        {
            var sav = cs.Control.SimpleAudioVolume;
            if (_testMuted.Remove(cs.Key) && sav.Mute) sav.Mute = false;
            if (_sessionVolumes.TryGetOriginal(cs.Key, out var orig) && MathF.Abs(sav.Volume - orig) > 0.0001f)
                sav.Volume = orig;
        }
        catch { /* session already gone */ }
        _sessionVolumes.Forget(cs.Key);
    }

    private void RestoreAll()
    {
        lock (_scanLock) RestoreAllLocked();
    }

    private void RestoreAllLocked()
    {
        foreach (var cs in _cache)
        {
            try
            {
                var sav = cs.Control.SimpleAudioVolume;
                if (_testMuted.Contains(cs.Key) && sav.Mute) sav.Mute = false;
                if (_sessionVolumes.TryGetOriginal(cs.Key, out var orig) && MathF.Abs(sav.Volume - orig) > 0.0001f)
                    sav.Volume = orig;
            }
            catch { }
        }

        _sessionVolumes.Clear();
        _testMuted.Clear();
        foreach (var cs in _cache) try { cs.Control.Dispose(); } catch { }
        _cache.Clear();
        _rescanRequested = true;
        DuckRestoreJournal.Delete();
        _journalWritten = false;

        // LastDiscordDeviceId / Names are the user's device pick — keep them.
        LastDiscordSessionCount = 0;
        LastDiscordOriginalVolume = null;
        LastDiscordAppliedVolume = null;
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private bool MatchesDuckList(string? appName)
    {
        if (string.IsNullOrEmpty(appName)) return false;
        foreach (var m in ProcessNameMatches)
            if (!string.IsNullOrEmpty(m) && appName.Contains(m, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var m in ExtraMatches)
            if (!string.IsNullOrEmpty(m) && appName.Contains(m, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string? SafeProcessName(uint pid)
    {
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; }
        catch { return null; }
    }

    internal static string SessionKey(AudioSessionControl session, uint pid)
    {
        try
        {
            var ident = session.GetSessionInstanceIdentifier;
            if (!string.IsNullOrEmpty(ident)) return ident;
        }
        catch { }
        return "pid:" + pid;
    }

    // Name for an audio session: process name, else the exe parsed from the
    // session instance identifier (works when Electron sub-processes deny
    // OpenProcess), else the session display name.
    internal static string? GetSessionAppName(AudioSessionControl session, uint pid)
    {
        var procName = SafeProcessName(pid);
        if (!string.IsNullOrEmpty(procName)) return procName;
        try
        {
            var ident = session.GetSessionInstanceIdentifier;
            var pipe = ident?.IndexOf('|') ?? -1;
            if (ident is not null && pipe >= 0)
            {
                var path = ident[(pipe + 1)..];
                var pct = path.IndexOf('%');
                if (pct > 0) path = path[..pct];
                var file = System.IO.Path.GetFileNameWithoutExtension(path);
                if (!string.IsNullOrEmpty(file)) return file;
            }
        }
        catch { }
        try
        {
            var dn = session.DisplayName;
            if (!string.IsNullOrEmpty(dn)) return dn;
        }
        catch { }
        return null;
    }
}
