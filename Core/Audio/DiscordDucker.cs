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

    // "Discord" also matches DiscordPTB / DiscordCanary / DiscordDevelopment.
    public string[] ProcessNameMatches { get; set; } = { "Discord", "Vesktop", "ArmCord", "WebCord", "Dorion" };
    public string[] ExtraMatches { get; set; } = Array.Empty<string>();

    // Also lower (and when hard-ducked, mute) the master of Discord's device.
    // Needed for USB speakerphones whose DSP ignores per-app volume. Only ever
    // applied to the ONE locked Discord device.
    public bool DuckDeviceMasterAlso { get; set; }

    // ── diagnostics / UI ────────────────────────────────────────────────
    public string LastSeenProcessNames { get; private set; } = "";
    public float? LastDiscordOriginalVolume { get; private set; }
    public float? LastDiscordAppliedVolume { get; private set; }
    public string LastDiscordDeviceNames { get; private set; } = "";
    public float LastDiscordPeak { get; private set; }
    public string? LastDiscordDeviceId { get; set; }

    /// <summary>
    /// The device the USER picked for Discord, or null for automatic. Only this
    /// restricts which sessions are ducked. LastDiscordDeviceId is just what the
    /// last scan detected (it used to double as the lock, so after the first scan
    /// Discord sessions on other devices were dropped while still ducked).
    /// </summary>
    public string? PinnedDeviceId { get; set; }
    public int LastDiscordSessionCount { get; private set; }
    public bool IsCurrentlyDucking { get; private set; }
    public float CurrentDuckAmount { get; private set; }
    public bool IsRunning => _loopTask is not null;

    private DateTime _forceUntilUtc = DateTime.MinValue;
    private volatile bool _inForceTest;

    private readonly DuckVolumeTracker<string> _sessionVolumes = new();
    private readonly DuckVolumeTracker<string> _deviceVolumes = new();
    private readonly Dictionary<string, bool> _deviceOriginalMute = new();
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
    private MMDevice? _lockedDevice;          // for master-volume ducking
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

                float target = shouldDuck ? 1f : 0f;
                // One-pole envelope on MEASURED time: Windows timers tick at about 31 ms,
                // not 20 ms, which used to make attack and release 1.5× slower than set.
                float dtMs = (float)Math.Clamp(tickClock.Elapsed.TotalMilliseconds, 1, 200);
                tickClock.Restart();
                float tau = Math.Max(1, target > currentDuck ? AttackMs : ReleaseMs);
                currentDuck += (target - currentDuck) * (1f - MathF.Exp(-dtMs / tau));
                // End the exponential tail once it is inaudible (≈4.6 τ): the volume
                // then snaps back to the exact original instead of crawling there.
                if (!shouldDuck && currentDuck < 0.01f) currentDuck = 0f;
                CurrentDuckAmount = currentDuck;
                IsCurrentlyDucking = currentDuck > 0.05f;

                lock (_scanLock)
                {
                    if (_rescanRequested || (now - _lastScanUtc).TotalMilliseconds >= RescanIntervalMs)
                        Rescan(enumerator, ignoreLock: false);
                    Apply(currentDuck);
                }
            }
            catch { /* per-tick races — retry next poll */ }

            try { Task.Delay(PollMs, ct).Wait(ct); } catch { }
        }

        lock (_scanLock) RestoreAllLocked();
        CurrentDuckAmount = 0f;
    }

    // ── enumeration (≤ 1×/s) ────────────────────────────────────────────

    private void Rescan(MMDeviceEnumerator enumerator, bool ignoreLock)
    {
        _rescanRequested = false;
        _lastScanUtc = DateTime.UtcNow;

        var seen = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var fresh = new List<CachedSession>();
        string? bestDevId = null, bestDevName = null;
        float bestPeak = 0f;

        var lockedId = PinnedDeviceId;
        bool isLocked = !ignoreLock && !string.IsNullOrEmpty(lockedId);

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            bool keepDevice = false;
            try
            {
                string devId = device.ID;
                if (isLocked && !string.Equals(devId, lockedId, StringComparison.OrdinalIgnoreCase))
                    continue;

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
                        if (peak > bestPeak || bestDevId is null)
                        {
                            bestPeak = peak;
                            bestDevId = devId;
                            try { bestDevName = device.FriendlyName; } catch { }
                        }
                        fresh.Add(new CachedSession { Pid = pid, Key = SessionKey(s, pid), Name = name, Control = s, DeviceId = devId });
                        keep = true;
                    }
                    catch { }
                    finally { if (!keep) try { s?.Dispose(); } catch { } }
                }

                if (!string.IsNullOrEmpty(PinnedDeviceId) &&
                    string.Equals(devId, PinnedDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    try { _lockedDevice?.Dispose(); } catch { }
                    _lockedDevice = device;
                    keepDevice = true;
                }
            }
            catch { /* endpoint unreachable (sleeping BT, unplugged HDMI…) */ }
            finally { if (!keepDevice) try { device.Dispose(); } catch { } }
        }

        // A session that leaves the list (other device pinned, app closed) gets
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
        if (fresh.Count > 0)
        {
            LastDiscordDeviceId = bestDevId;
            LastDiscordDeviceNames = bestDevName ?? "";
        }
    }

    // ── per tick (20 ms) ────────────────────────────────────────────────

    private void Apply(float duck)
    {
        bool forceMute = _inForceTest && duck > 0.3f;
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
                    var write = _sessionVolumes.Update(cs.Key, sav.Volume, duck, DuckAmount);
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

        if (DuckDeviceMasterAlso && _lockedDevice is not null)
        {
            try
            {
                var ep = _lockedDevice.AudioEndpointVolume;
                var id = _lockedDevice.ID;
                if (!_deviceOriginalMute.ContainsKey(id)) _deviceOriginalMute[id] = ep.Mute;

                var write = _deviceVolumes.Update(id, ep.MasterVolumeLevelScalar, duck, DuckAmount);
                if (write is float v) { ep.MasterVolumeLevelScalar = v; anyWrite = true; }

                bool shouldMute = duck * DuckAmount > 0.5f || (_deviceOriginalMute[id] && duck < DuckVolumeTracker<string>.IdleThreshold);
                if (ep.Mute != shouldMute) ep.Mute = shouldMute;
            }
            catch { _rescanRequested = true; }
        }

        // crash-safety journal: written when a duck begins, removed at idle
        if (anyWrite && duck >= DuckVolumeTracker<uint>.IdleThreshold && !_journalWritten)
        {
            WriteJournal();
            _journalWritten = true;
        }
        else if (_journalWritten && duck < DuckVolumeTracker<uint>.IdleThreshold &&
                 !_sessionVolumes.HasPendingDuck && !_deviceVolumes.HasPendingDuck)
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
        foreach (var (id, v) in _deviceVolumes.Originals)
            data.Devices.Add(new DuckRestoreJournal.DeviceEntry
            {
                Id = id, Volume = v,
                WasMuted = _deviceOriginalMute.TryGetValue(id, out var m) && m,
            });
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

        if (_deviceVolumes.Originals.Count > 0)
        {
            try
            {
                var enumerator = new MMDeviceEnumerator();
                foreach (var (id, vol) in _deviceVolumes.Originals)
                {
                    try
                    {
                        using var dev = enumerator.GetDevice(id);
                        var ep = dev.AudioEndpointVolume;
                        ep.Mute = _deviceOriginalMute.TryGetValue(id, out var m) && m;
                        ep.MasterVolumeLevelScalar = vol;
                    }
                    catch { }
                }
            }
            catch { }
        }

        _sessionVolumes.Clear();
        _deviceVolumes.Clear();
        _deviceOriginalMute.Clear();
        _testMuted.Clear();
        foreach (var cs in _cache) try { cs.Control.Dispose(); } catch { }
        _cache.Clear();
        try { _lockedDevice?.Dispose(); } catch { }
        _lockedDevice = null;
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
