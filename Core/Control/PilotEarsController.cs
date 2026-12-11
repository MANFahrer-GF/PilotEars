using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using NAudio.CoreAudioApi;
using PilotEars.Audio;

namespace PilotEars.Control;

/// <summary>
/// The whole of PilotEars without a window: owns the audio engine, the Discord
/// ducker, the settings and presets, vPilot detection and reconnecting after a
/// device loss. The window and the remote-control pipe are two equal clients.
///
/// Thread safety: every method may be called from any thread; all work runs
/// serialized on one internal thread. Events are raised on that thread (meters
/// on a timer thread). Handlers must not block on another thread that is itself
/// waiting for the controller (the window uses Dispatcher.BeginInvoke).
/// </summary>
public sealed class PilotEarsController : IDisposable
{
    public const int ApiVersion = 1;

    private readonly SerialWorker _worker = new("PilotEars controller");
    private readonly AudioEngine _engine = new();
    private readonly DiscordDucker _ducker;
    private readonly string _settingsPath;
    private readonly Func<bool> _vpilotProbe;
    private readonly Timer _watchTimer;
    private readonly Timer _meterTimer;
    private readonly Timer _saveTimer;
    private readonly List<MeterTap> _taps = new();

    private volatile Settings _cfg;
    private readonly Input.PttWatcher _ptt = new();
    private volatile StrongBox<Input.PttBinding>? _pttBox;
    private CancellationTokenSource? _captureCts;
    private volatile ControllerStatus _status = null!;   // set in the constructor
    private EngineState _state;
    private int _reconnectAttempts;
    private ControllerError? _lastError;
    private bool _vpilot, _wasVPilot;
    private volatile bool _ducking;
    private string? _activePreset;
    private bool _activePresetIsCustom;
    private MMDevice? _inDev, _outDev;
    private int _meterBusy;
    private volatile bool _disposed;
    private int _runId;            // +1 per successful start: stale device-loss events are ignored
    private long _latencyRestartAt;   // TickCount64 from which a buffer change may restart the audio; 0 = none
    private long _quietSince;         // TickCount64 since the input is quiet; 0 = radio audio right now
    internal const int LatencyRestartDelayMs = 600;
    internal const int RadioPauseMs = 300;
    /// <summary>Below this input envelope (≈ -50 dBFS) the frequency counts as quiet.</summary>
    internal const float QuietEnvelope = 0.003f;
    private bool _duckerForTest;   // ducker loop started only for testDucking (engine off)
    private readonly IAutoStart _autoStart;
    private readonly SemaphoreSlim _toneLock = new(1, 1);
    private long _detailsWantedUntil;   // TickCount64; the source meter is read only while someone asks for details
    private long _lastSourceSignal;     // TickCount64 of the last source peak above SourceSignalDb; 0 = none yet
    private int _sourcePeakBits;        // loudest source peak since the last GetDetails (float bits)
    private MMDevice? _sourceMeter;     // meter tick only (guarded by _meterBusy)
    private string? _sourceMeterId;
    private long _sourceRetryAt;
    /// <summary>A source peak above this counts as "vPilot's audio arrives" (as in the window).</summary>
    internal const float SourceSignalDb = -55f;
    internal const int SourceSignalHoldMs = 2000;
    /// <summary>After a details request the source meter is read for this long.</summary>
    internal const int DetailsWatchMs = 5000;
    private const int SourceRetryMs = 2000;

    /// <summary>Raised whenever <see cref="Status"/> changes.</summary>
    public event Action<ControllerStatus>? StatusChanged;
    /// <summary>New settings and the object passed as source to the change (null = not a UI).</summary>
    public event Action<Settings, object?>? ConfigChanged;
    /// <summary>Something went wrong without anyone asking (device lost, auto-start failed).</summary>
    public event Action<ControllerError>? Error;

    /// <param name="settingsPath">Default: the user's settings.json.</param>
    /// <param name="vpilotProbe">"Is vPilot/xPilot running?" — replaceable for tests.</param>
    /// <param name="autoStart">"Start with Windows" switch. Default: the user's Run key; tests pass a fake.</param>
    public PilotEarsController(string? settingsPath = null, Func<bool>? vpilotProbe = null, IAutoStart? autoStart = null)
    {
        _autoStart = autoStart ?? new RegistryAutoStart();
        _settingsPath = settingsPath ?? Settings.FilePath;
        _cfg = Settings.Load(_settingsPath);
        _cfg.CustomPresets ??= new();   // a hand-edited file may say null
        _cfg.CustomPresets.RemoveAll(p => p is null);
        _cfg.ExtraClientPrograms = VatsimClients.Clean(_cfg.ExtraClientPrograms);   // a hand-edited file may hold anything
        bool migrated = Presets.MigrateOldVatsim(_cfg);
        _vpilotProbe = vpilotProbe ?? (() => DetectVPilot(_cfg.ExtraClientPrograms));
        // Ducker triggers off the smoothed envelope (stable across syllable gaps),
        // not the raw peak (would flutter and pump on speech).
        _ducker = new DiscordDucker(() => _engine.CurrentInputEnvelope);
        _ducker.PttPressedProvider = () => _pttBox is { } b && _ptt.IsPressed(b.Value);
        // remember which run died: a loss event that is still queued when the
        // devices were switched must not tear down the new, healthy chain
        _engine.UnexpectedlyStopped += ex =>
        {
            int run = Volatile.Read(ref _runId);
            _worker.Post(() => OnEngineLost(ex, run));
        };

        _worker.Invoke(() =>
        {
            ApplyToEngine(_cfg);
            ApplyToDucker(_cfg);
            RecomputeActivePreset();
            _status = BuildStatus();
        });

        _watchTimer = new Timer(_ => WatchTick(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        _meterTimer = new Timer(_ => MeterTick(), null, 33, 33);
        _saveTimer = new Timer(_ => _worker.Post(SaveNow), null, Timeout.Infinite, Timeout.Infinite);
        if (migrated) _worker.Invoke(SaveNow);   // after the timers: SaveNow stops the save timer
    }

    // ═══════════════════════════ read-only state ═══════════════════════════

    /// <summary>Current settings. Treat as read-only: change them through <see cref="UpdateConfig"/>.</summary>
    public Settings Config => _cfg;
    public ControllerStatus Status => _status;
    public bool IsRunning => _status.State == EngineState.Running;
    public EngineState State => _status.State;
    public string? ActivePreset => _status.ActivePreset;
    public bool ActivePresetIsCustom => _status.ActivePresetIsCustom;

    /// <summary>For displays and diagnostics only (levels, formats, buffer state).</summary>
    public AudioEngine Engine => _engine;
    /// <summary>For displays only (which Discord device was found, live duck amount).</summary>
    public DiscordDucker Ducker => _ducker;

    // ═══════════════════════════ start / stop ═══════════════════════════

    /// <exception cref="ControllerException">no_devices, same_device, device_not_found, already_running, start_failed</exception>
    public ControllerStatus Start() => _worker.Invoke(() =>
    {
        ThrowIfDisposed();
        if (_state == EngineState.Reconnecting) _state = EngineState.Off;   // a manual start wins
        try
        {
            StartCore();
        }
        catch (ControllerException ex) when (ex.Code != ErrorCodes.AlreadyRunning)
        {
            _lastError = new(ex.Code, ex.Message);
            Publish();
            throw;
        }
        Publish();
        return _status;
    });

    public ControllerStatus Stop() => _worker.Invoke(() =>
    {
        StopCore();
        _state = EngineState.Off;
        _reconnectAttempts = 0;
        Publish();
        return _status;
    });

    /// <summary>Hold-to-compare: the original signal, same delay (no time jump).</summary>
    public bool Bypass
    {
        get => _engine.Bypass;
        set => _worker.Invoke(() => { if (_disposed) return; _engine.Bypass = value && _engine.IsRunning; Publish(); });
    }

    /// <summary>
    /// Switches bypass off without waiting (a pipe client that held it went away;
    /// also safe at shutdown when the worker may be stuck in a driver call).
    /// </summary>
    internal void ReleaseBypass()
    {
        try { _worker.Post(() => { if (_disposed) return; _engine.Bypass = false; Publish(); }); }
        catch { /* already shut down */ }
    }

    private void StartCore()
    {
        if (_engine.IsRunning) throw new ControllerException(ErrorCodes.AlreadyRunning, "already running");
        var c = _cfg;
        if (string.IsNullOrEmpty(c.InputDeviceId) || string.IsNullOrEmpty(c.OutputDeviceId))
            throw new ControllerException(ErrorCodes.NoDevices, "source and output device must be chosen first");
        if (string.Equals(c.InputDeviceId, c.OutputDeviceId, StringComparison.OrdinalIgnoreCase))
            throw new ControllerException(ErrorCodes.SameDevice, "source and output must be different devices");

        var inDev = ResolveDevice(c.InputDeviceId);
        var outDev = ResolveDevice(c.OutputDeviceId);
        if (inDev is null || outDev is null)
        {
            inDev?.Dispose();
            outDev?.Dispose();
            throw new ControllerException(ErrorCodes.DeviceNotFound,
                (inDev is null ? "source" : "output") + " device is not available");
        }
        try
        {
            _engine.Start(inDev, outDev, c.LatencyMs);
        }
        catch (Exception ex)
        {
            _engine.Stop();
            inDev.Dispose();
            outDev.Dispose();
            throw new ControllerException(ErrorCodes.StartFailed, ex.Message, ex);
        }
        _inDev = inDev;
        _outDev = outDev;
        ApplyToEngine(c);
        ApplyToDucker(c);
        _engine.Bypass = false;
        // The loop always runs (detection + meters); Enabled gates volume changes.
        _ducker.Start();
        _duckerForTest = false;   // the engine owns the loop now
        Interlocked.Increment(ref _runId);
        _state = EngineState.Running;
        _lastError = null;
        // this start already uses the current buffer: a pending buffer restart is done
        Volatile.Write(ref _latencyRestartAt, 0);
    }

    private void StopCore()
    {
        _ducker.Stop();
        _engine.Stop();
        try { _inDev?.Dispose(); } catch { }
        try { _outDev?.Dispose(); } catch { }
        _inDev = _outDev = null;
        _ducking = false;
        Volatile.Write(ref _quietSince, 0);   // a pause measured before the stop says nothing about the next run
        _engine.Bypass = false;   // stopped or lost: nothing to compare, never report "original" on
    }

    // Device loss (unplug, BT sleep, driver reset) → keep retrying every 2 s.
    private void OnEngineLost(Exception? ex, int run)
    {
        if (_disposed || run != _runId) return;   // a later start already replaced that chain
        if (!_engine.IsRunning) return;   // capture + playback both report it — handle once
        StopCore();
        _state = EngineState.Reconnecting;
        _reconnectAttempts = 0;
        _lastError = new(ErrorCodes.DeviceLost, ex?.Message ?? "audio device stopped");
        Publish();
        Error?.Invoke(_lastError);
    }

    /// <summary>Test hook: behaves as if the audio device had just vanished.</summary>
    internal void SimulateDeviceLost() =>
        _worker.Invoke(() => OnEngineLost(new IOException("simulated device loss"), _runId));

    // ═══════════════════════════ settings / presets ═══════════════════════════

    /// <summary>
    /// Changes settings atomically: copy, edit, validate, apply, save.
    /// Device changes while running restart the audio with the new devices.
    /// </summary>
    /// <param name="source">Passed back in <see cref="ConfigChanged"/> so a UI can ignore its own echo.</param>
    /// <param name="saveNow">false = save shortly after (slider drags write once, not 60 times).</param>
    /// <exception cref="ControllerException">invalid_value, device_not_found</exception>
    public Settings UpdateConfig(Action<Settings> edit, object? source = null, bool saveNow = false) =>
        ReplaceConfig(old => { var next = old.Clone(); edit(next); return next; }, source, saveNow);

    /// <summary>Pipe form: replaces the given fields (camelCase names, as in getConfig).</summary>
    /// <remarks>
    /// "startWithWindows" is not stored in settings.json: Windows' Run key is the
    /// truth. It is set only after every other field passed validation, and the
    /// other fields only after it was set: a refused patch changes nothing.
    /// </remarks>
    public Settings SetConfig(JsonObject patch, object? source = null) => _worker.Invoke(() =>
    {
        ThrowIfDisposed();
        var rest = (JsonObject)patch.DeepClone();
        bool? startWithWindows = null;
        var key = rest.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, ConfigRules.StartWithWindows, StringComparison.OrdinalIgnoreCase));
        if (key is not null)
        {
            startWithWindows = rest[key]?.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.True => true,
                System.Text.Json.JsonValueKind.False => false,
                _ => throw new ControllerException(ErrorCodes.InvalidValue, "startWithWindows must be true or false"),
            };
            rest.Remove(key);
        }

        // "pttBinding": "capture" is no value: it starts assigning the key (StartPttCapture)
        bool capture = false;
        var pk = rest.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, "pttBinding", StringComparison.OrdinalIgnoreCase));
        if (pk is not null && rest[pk] is JsonValue pv && pv.TryGetValue<string>(out var ps) && ps == PttCaptureValue)
        {
            rest.Remove(pk);
            capture = true;
        }

        // dry run first (same thread, nothing can change in between)
        ConfigRules.Validate(_cfg, ConfigRules.Merge(_cfg, rest), DeviceExists);
        if (startWithWindows is { } on && on != _autoStart.IsEnabled && !_autoStart.SetEnabled(on))
            throw new ControllerException(ErrorCodes.Internal, "Windows refused to change the autostart entry");
        var result = ReplaceConfig(old =>
        {
            var next = ConfigRules.Merge(old, rest);
            if (next.PttBinding != old.PttBinding) next.PttDeviceName = null;   // the stored name belonged to the old key
            return next;
        }, source, saveNow: true);
        if (capture) StartPttCapture(source);
        else if (pk is not null) CancelPttCapture();   // an explicit key (or none) ends a running capture
        return result;
    });

    // ═══════════════════════════ push-to-talk ═══════════════════════════

    /// <summary>setConfig value of "pttBinding" that starts assigning instead of setting a key.</summary>
    public const string PttCaptureValue = "capture";
    private const int PttCaptureSeconds = 10;

    /// <summary>True while PilotEars waits for the next key or joystick button (≤ 10 s).</summary>
    public bool PttCapturing => Volatile.Read(ref _captureCts) is not null;

    /// <summary>
    /// Waits up to 10 s for the next key, mouse button (not left/right) or
    /// joystick button and stores it as the push-to-talk key. A second call
    /// starts over; a timeout keeps the old key.
    /// </summary>
    public void StartPttCapture(object? source = null)
    {
        if (_disposed) return;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _captureCts, cts)?.Cancel();
        _ = Task.Run(async () =>
        {
            (Input.PttBinding Binding, string? DeviceName)? got = null;
            try { got = await _ptt.CaptureAsync(TimeSpan.FromSeconds(PttCaptureSeconds), cts.Token).ConfigureAwait(false); }
            catch { }
            if (Interlocked.CompareExchange(ref _captureCts, null, cts) != cts) return;   // a newer capture took over
            cts.Dispose();
            if (got is { } g && !_disposed)
            {
                try { UpdateConfig(s => { s.PttBinding = g.Binding.ToString(); s.PttDeviceName = g.DeviceName; }, source, saveNow: true); }
                catch { }
            }
        });
    }

    /// <summary>Stops a running capture; the old key stays.</summary>
    public void CancelPttCapture() => Interlocked.Exchange(ref _captureCts, null)?.Cancel();

    /// <summary>"Start with Windows": PilotEars' own entry in the user's Run key.</summary>
    public bool StartWithWindows => _autoStart.IsEnabled;

    /// <summary>Switches "start with Windows"; raises <see cref="ConfigChanged"/> so every client shows it.</summary>
    /// <exception cref="ControllerException">internal_error when Windows refused the change</exception>
    public void SetStartWithWindows(bool on, object? source = null) =>
        SetConfig(new JsonObject { [ConfigRules.StartWithWindows] = on }, source);

    private Settings ReplaceConfig(Func<Settings, Settings> make, object? source, bool saveNow, Action? beforePublish = null) => _worker.Invoke(() =>
    {
        ThrowIfDisposed();
        var old = _cfg;
        var next = make(old);
        next.InputDeviceId = NullIfEmpty(next.InputDeviceId);
        next.OutputDeviceId = NullIfEmpty(next.OutputDeviceId);
        next.DiscordSourceDeviceId = NullIfEmpty(next.DiscordSourceDeviceId);
        next.PttBinding = NullIfEmpty(next.PttBinding);
        ConfigRules.Validate(old, next, DeviceExists);
        _cfg = next;

        ApplyToEngine(next);
        ApplyToDucker(next);
        if (!SameId(old.DiscordSourceDeviceId, next.DiscordSourceDeviceId) && next.DiscordSourceDeviceId is not null)
            _ducker.LastDiscordDeviceId = next.DiscordSourceDeviceId;
        RecomputeActivePreset();

        bool devicesChanged = !SameId(old.InputDeviceId, next.InputDeviceId) || !SameId(old.OutputDeviceId, next.OutputDeviceId);
        // The buffer is fixed when the audio opens: a new value takes effect with a
        // restart. Done shortly after the last change (a slider drag changes it many
        // times) and only in a radio pause, so nobody hears the gap (MeterTick).
        if (old.LatencyMs != next.LatencyMs && _engine.IsRunning && !devicesChanged)
            Volatile.Write(ref _latencyRestartAt, Environment.TickCount64 + LatencyRestartDelayMs);
        if (devicesChanged && _engine.IsRunning)
        {
            // switch devices on the fly — a brief gap, like changing tracks
            StopCore();
            _state = EngineState.Off;
            try { StartCore(); }
            catch (ControllerException ex)
            {
                _lastError = new(ex.Code, ex.Message);
                Error?.Invoke(_lastError);
            }
        }

        beforePublish?.Invoke();
        if (saveNow) SaveNow(); else _saveTimer.Change(400, Timeout.Infinite);
        ConfigChanged?.Invoke(next, source);
        Publish();
        return next;
    });

    /// <summary>Applies a built-in mode or a saved preset.</summary>
    /// <param name="custom">true = only saved presets, false = only built-in, null = built-in first.</param>
    /// <exception cref="ControllerException">preset_not_found</exception>
    public Settings ApplyPreset(string name, bool? custom = null, object? source = null) => _worker.Invoke(() =>
    {
        var builtin = custom == true ? null : Presets.Builtin(name);
        var saved = builtin is null && custom != false
            ? _cfg.CustomPresets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            : null;
        if (builtin is null && saved is null)
            throw new ControllerException(ErrorCodes.PresetNotFound, $"no preset named '{name}'");

        var result = ReplaceConfig(old => { var s = old.Clone(); Apply(s); return s; }, source, saveNow: true,
            beforePublish: () =>
            {
                // set before the status goes out: clients never see a wrong preset in between
                _activePreset = builtin is not null ? name : saved!.Name;
                _activePresetIsCustom = builtin is null;
            });
        return result;

        void Apply(Settings s)
        {
            if (builtin is { } m)
            {
                (s.NormalizerTargetDb, s.LimiterCeilingDb, s.LimiterReleaseMs, s.LimiterLookaheadMs) = (m.Target, m.Ceiling, m.Release, m.Lookahead);
                if (!float.IsNaN(m.Latency)) s.LatencyMs = (int)m.Latency;   // running audio restarts in the next radio pause
            }
            else
            {
                (s.NormalizerTargetDb, s.LimiterCeilingDb, s.LimiterReleaseMs, s.LimiterLookaheadMs, s.Pan) =
                    (saved!.TargetDb, saved.CeilingDb, saved.ReleaseMs, saved.LookaheadMs, saved.Pan);
            }
        }
    });

    public IReadOnlyList<(string Name, bool BuiltIn)> ListPresets()
    {
        var list = Presets.BuiltinNames.Select(n => (n, true)).ToList();
        list.AddRange(_cfg.CustomPresets.Select(p => (p.Name, false)));
        return list;
    }

    // Keeps the explicitly chosen preset while its values still apply; otherwise
    // lights up the built-in mode the values match (or none).
    private void RecomputeActivePreset()
    {
        var c = _cfg;
        if (_activePreset is not null)
        {
            bool stillValid = _activePresetIsCustom
                ? c.CustomPresets.FirstOrDefault(p => p.Name == _activePreset) is { } p && Presets.Matches(c, p)
                : Presets.Builtin(_activePreset) is { } m && Presets.Matches(c, m);
            if (stillValid) return;
        }
        _activePreset = Presets.BuiltinNames.FirstOrDefault(n => Presets.Matches(c, Presets.Builtin(n)!.Value));
        _activePresetIsCustom = false;
    }

    private void SaveNow()
    {
        _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _cfg.Save(_settingsPath);
    }

    private void ApplyToEngine(Settings c)
    {
        _engine.NormalizerTargetDb = c.NormalizerTargetDb;
        _engine.LimiterCeilingDb = c.LimiterCeilingDb;
        _engine.LimiterReleaseMs = c.LimiterReleaseMs;
        _engine.LimiterLookaheadMs = c.LimiterLookaheadMs;
        _engine.Pan = c.Pan;
    }

    private void ApplyToDucker(Settings c)
    {
        _ducker.PttEnabled = c.PttDuckEnabled;
        _ducker.PttDuckAmount = c.PttDuckAmount;
        _pttBox = Input.PttBinding.TryParse(c.PttBinding, out var ptt) ? new StrongBox<Input.PttBinding>(ptt) : null;
        _ducker.Enabled = c.DuckEnabled;
        _ducker.DuckAmount = c.DuckAmount;
        _ducker.TriggerThreshold = c.DuckThreshold;
        _ducker.AttackMs = Math.Max(1, c.DuckAttackMs);
        _ducker.ReleaseMs = Math.Max(1, c.DuckReleaseMs);
        // A picked device is only shown first; Discord is ducked on every device (2.0.5).
        _ducker.PinnedDeviceId = c.DiscordSourceDeviceId;
    }

    // ═══════════════════════════ Discord ═══════════════════════════

    /// <summary>Finds the device Discord plays on and picks it as the shown device (ducking covers every device).</summary>
    /// <exception cref="ControllerException">discord_not_found</exception>
    public async Task<DiscordDetection> AutoDetectDiscordAsync(object? source = null)
    {
        // Free scan across all devices with a few retries — Discord's session
        // can be momentarily inactive. The scan ignores the pinned device.
        bool found = await _ducker.ScanWithRetryAsync(attempts: 4, delayMs: 150).ConfigureAwait(false);

        var id = _ducker.LastDiscordDeviceId;
        var names = _ducker.LastDiscordDeviceNames;
        if (!found || string.IsNullOrEmpty(id))
            throw new ControllerException(ErrorCodes.DiscordNotFound, "no Discord audio session found");
        UpdateConfig(s => s.DiscordSourceDeviceId = id, source, saveNow: true);
        return new DiscordDetection(id, names, "session");   // only Discord's own sessions, never the device (2.0.4)
    }

    /// <summary>Ducks Discord for 2 s; returns how many sessions reacted (0 = none found).</summary>
    public async Task<int> TestDuckingAsync()
    {
        // The controller owns the ducker loop. With the engine off, start it here
        // for the test and stop it afterwards, unless a start took it over meanwhile.
        // (Left to ForceDuckAsync, its own Stop() would end the loop of an engine
        // started during the test: ducking silently gone until the next restart.)
        _worker.Invoke(() =>
        {
            ThrowIfDisposed();
            if (!_ducker.IsRunning) { _ducker.Start(); _duckerForTest = true; }
        });
        try
        {
            return await _ducker.ForceDuckAsync(2000).ConfigureAwait(false);
        }
        finally
        {
            await Task.Delay(Math.Max(_ducker.ReleaseMs, 200)).ConfigureAwait(false);   // let the volume come back
            _worker.Post(() =>
            {
                if (_duckerForTest && !_engine.IsRunning) _ducker.Stop();
                _duckerForTest = false;
            });
        }
    }

    /// <summary>
    /// The setup chime on the saved output device (the same as the window's
    /// "Test tone" button). Plays alongside a running engine; a second request
    /// while one is playing waits for it.
    /// </summary>
    /// <returns>Id of the device it played on.</returns>
    /// <exception cref="ControllerException">no_devices, device_not_found, start_failed</exception>
    public async Task<string> PlayTestToneAsync()
    {
        var (id, dev) = _worker.Invoke(() =>
        {
            ThrowIfDisposed();
            var outId = _cfg.OutputDeviceId;
            if (string.IsNullOrEmpty(outId)) throw new ControllerException(ErrorCodes.NoDevices, "no output device chosen");
            var d = ResolveDevice(outId) ?? throw new ControllerException(ErrorCodes.DeviceNotFound, "output device not found");
            return (outId, d);
        });
        await _toneLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await TestTone.PlayAsync(dev).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ControllerException)
        {
            throw new ControllerException(ErrorCodes.StartFailed, "test tone failed: " + ex.Message, ex);
        }
        finally
        {
            _toneLock.Release();
            dev.Dispose();
        }
        return id;
    }

    // ═══════════════════════════ devices ═══════════════════════════

    public IReadOnlyList<DeviceInfo> GetDevices() => _worker.Invoke(() =>
    {
        var result = new List<DeviceInfo>();
        try
        {
            using var en = new MMDeviceEnumerator();
            string? def = null;
            try { using var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); def = d.ID; } catch { }
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (d) result.Add(new DeviceInfo(d.ID, d.FriendlyName, SameId(d.ID, def)));
            }
        }
        catch { /* no audio service: empty list */ }
        return (IReadOnlyList<DeviceInfo>)result;
    });

    private bool DeviceExists(string id) => GetDevices().Any(d => SameId(d.Id, id));

    private static MMDevice? ResolveDevice(string id)
    {
        try
        {
            var d = new MMDeviceEnumerator().GetDevice(id);
            if (d.State == DeviceState.Active) return d;
            d.Dispose();
        }
        catch { }
        return null;
    }

    // ═══════════════════════════ meters ═══════════════════════════

    /// <summary>A private view of the 30 Hz meter stream; dispose to stop it.</summary>
    public MeterTap CreateMeterTap()
    {
        MeterTap? tap = null;
        tap = new MeterTap(t => { lock (_taps) _taps.Remove(t); });
        lock (_taps) _taps.Add(tap);
        return tap;
    }

    private void MeterTick()
    {
        if (Interlocked.Exchange(ref _meterBusy, 1) == 1) return;
        try
        {
            bool ducking = _ducker.IsCurrentlyDucking && _engine.IsRunning;
            if (ducking != _ducking)
            {
                _ducking = ducking;
                _worker.Post(Publish);
            }
            SampleSource();
            if (!_engine.IsRunning) return;
            CheckLatencyRestart(Environment.TickCount64, !_engine.IsReceiving || _engine.CurrentInputEnvelope < QuietEnvelope);
            // max-hold since the last tick → no peak is ever missed
            var snap = new MeterSnapshot(
                MeterSnapshot.ToDb(_engine.TakeInputPeak()),
                MeterSnapshot.ToDb(_engine.CurrentInputEnvelope),
                _engine.CurrentAgcGainDb,
                MathF.Min(0, _engine.CurrentLimiterReductionDb),
                MeterSnapshot.ToDb(_engine.TakeOutputPeak()),
                Math.Clamp(1 - _ducker.CurrentDuckAmount * _ducker.DuckAmount, 0, 1));
            MeterTap[] taps;
            lock (_taps) taps = _taps.ToArray();
            foreach (var t in taps) t.Add(snap);
        }
        catch { }
        finally { Volatile.Write(ref _meterBusy, 0); }
    }

    // ═══════════════════════════ details (getStatus) ═══════════════════════════

    /// <summary>
    /// Discord, source signal and audio chain, as the window shows them. The source meter
    /// is read from the first request on and for <see cref="DetailsWatchMs"/> after the
    /// last one, so a client asks again about once a second.
    /// </summary>
    public ControllerDetails GetDetails()
    {
        long now = Environment.TickCount64;
        Volatile.Write(ref _detailsWantedUntil, now + DetailsWatchMs);
        float peak = BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref _sourcePeakBits, 0));
        var d = _ducker;
        var names = d.LastDiscordDeviceNames;
        bool found = !string.IsNullOrEmpty(names) && (d.LastDiscordSessionCount > 0 || !d.IsRunning);
        bool running = _engine.IsRunning;
        var discord = new DiscordInfo(found, names, d.LastDiscordSessionCount, running && d.IsCurrentlyDucking, d.LastSeenProcessNames);
        EngineDiagnostics? chain = null;
        var b = _engine.Bridge;
        if (running && b is not null)
            chain = new EngineDiagnostics(_engine.InputFormatDescription ?? "", _engine.OutputFormatDescription ?? "",
                Math.Round(b.AverageBufferedMs, 1), Math.Round(b.TargetMs, 1), Math.Round(b.DriftCorrectionPpm, 1), b.Underruns);
        return new ControllerDetails(discord, SourceSignalActive(now, Volatile.Read(ref _lastSourceSignal)),
            Math.Round(MeterSnapshot.ToDb(peak), 1), chain, GetPttInfo());
    }

    /// <summary>The push-to-talk key and whether it is held (also while the audio is off).</summary>
    public PttInfo GetPttInfo()
    {
        var box = _pttBox;
        bool capturing = PttCapturing;
        if (box is null) return new PttInfo(null, null, null, null, null, null, false, capturing);
        var b = box.Value;
        bool pressed;
        try { pressed = _ducker.IsRunning ? _ducker.PttHeld : _ptt.IsPressed(b); }
        catch { pressed = false; }
        return b.Kind switch
        {
            Input.PttKind.Key => new PttInfo(b.ToString(), "key", b.Code, Input.PttWatcher.KeyName(b.Code), null, null, pressed, capturing),
            Input.PttKind.Mouse => new PttInfo(b.ToString(), "mouse", b.Code, null, null, null, pressed, capturing),
            _ => new PttInfo(b.ToString(), "joystick", b.Code, null, _cfg.PttDeviceName, b.Code + 1, pressed, capturing),
        };
    }

    internal static bool SourceSignalActive(long now, long lastSignal) => lastSignal != 0 && now - lastSignal < SourceSignalHoldMs;

    /// <summary>Test hook: records a source peak as the meter tick would.</summary>
    internal void RecordSourcePeakForTest(float linear, long now) => RecordSourcePeak(linear, now);

    private void RecordSourcePeak(float linear, long now)
    {
        if (linear > BitConverter.Int32BitsToSingle(Volatile.Read(ref _sourcePeakBits)))
            Volatile.Write(ref _sourcePeakBits, BitConverter.SingleToInt32Bits(linear));
        if (MeterSnapshot.ToDb(linear) > SourceSignalDb) Volatile.Write(ref _lastSourceSignal, now);
    }

    // "Is vPilot's audio arriving at the source device?" — straight from the endpoint's
    // peak meter, so it works before the audio is switched on (like the window).
    private void SampleSource()
    {
        long now = Environment.TickCount64;
        if (now > Volatile.Read(ref _detailsWantedUntil) || _disposed)
        {
            DropSourceMeter();
            _sourceMeterId = null;
            return;
        }
        var id = _cfg.InputDeviceId;
        if (!SameId(id, _sourceMeterId))
        {
            DropSourceMeter();
            _sourceMeterId = id;
            _sourceRetryAt = 0;
        }
        if (_sourceMeter is null)
        {
            // a device that is off (Bluetooth asleep) is looked for again every 2 s
            if (string.IsNullOrEmpty(id) || now < _sourceRetryAt) return;
            _sourceMeter = ResolveDevice(id);
            if (_sourceMeter is null) { _sourceRetryAt = now + SourceRetryMs; return; }
        }
        float peak;
        try { peak = _sourceMeter.AudioMeterInformation.MasterPeakValue; }
        catch
        {
            DropSourceMeter();   // device gone: look for it again later
            _sourceRetryAt = now + SourceRetryMs;
            return;
        }
        RecordSourcePeak(peak, now);
    }

    private void DropSourceMeter()
    {
        try { _sourceMeter?.Dispose(); } catch { }
        _sourceMeter = null;
    }

    // ═══════════════════════════ vPilot / reconnect ═══════════════════════════

    /// <summary>
    /// A buffer change may restart the audio: it has settled (<paramref name="due"/> reached,
    /// 0 = nothing pending) and the frequency has been quiet for <see cref="RadioPauseMs"/>
    /// (<paramref name="quietSince"/>, 0 = radio audio right now).
    /// </summary>
    internal static bool LatencyRestartDue(long now, long due, long quietSince) =>
        due != 0 && now >= due && quietSince != 0 && now - quietSince >= RadioPauseMs;

    /// <summary>Restarts the audio for a changed buffer once the change has settled and the radio is quiet.</summary>
    internal void CheckLatencyRestart(long now, bool quiet)
    {
        if (!quiet) { Volatile.Write(ref _quietSince, 0); }
        else if (Volatile.Read(ref _quietSince) == 0) Volatile.Write(ref _quietSince, now);
        long due = Volatile.Read(ref _latencyRestartAt);
        if (!LatencyRestartDue(now, due, Volatile.Read(ref _quietSince))) return;
        if (Interlocked.CompareExchange(ref _latencyRestartAt, 0, due) != due) return;   // a newer change came in
        Interlocked.Increment(ref _latencyRestarts);
        _worker.Post(RestartForLatency);
    }

    private long _latencyRestarts;
    /// <summary>How often a buffer change restarted the audio (tests).</summary>
    internal long LatencyRestarts => Interlocked.Read(ref _latencyRestarts);

    /// <summary>Test hook: a buffer change is pending from <paramref name="at"/> on, as if made while running.</summary>
    internal void ScheduleLatencyRestartForTest(long at) => Volatile.Write(ref _latencyRestartAt, at);

    private void RestartForLatency()
    {
        if (_disposed || _state != EngineState.Running || !_engine.IsRunning) return;
        StopCore();
        try
        {
            _state = EngineState.Off;
            StartCore();
        }
        catch (ControllerException ex)
        {
            // Not a stop the pilot asked for: keep trying like after a device loss (WatchTick, every 2 s).
            _state = EngineState.Reconnecting;
            _reconnectAttempts = 0;
            _lastError = new(ex.Code, ex.Message);
            Error?.Invoke(_lastError);
        }
        Publish();
    }

    private void WatchTick()
    {
        bool vpilot;
        try { vpilot = _vpilotProbe(); } catch { return; }
        _worker.Post(() =>
        {
            if (_disposed) return;
            _vpilot = vpilot;
            // Rising edge only; never auto-stop (a vPilot restart must not kill audio).
            if (vpilot && !_wasVPilot && _cfg.AutoEngageOnVPilot && _state == EngineState.Off)
            {
                try { StartCore(); }
                catch (ControllerException ex)
                {
                    _lastError = new(ex.Code, ex.Message);
                    Error?.Invoke(_lastError);
                }
            }
            // only tracked while the option is on: switching it on with vPilot
            // already running starts the audio on the next tick (as before)
            _wasVPilot = vpilot && _cfg.AutoEngageOnVPilot;

            if (_state == EngineState.Reconnecting)
            {
                _reconnectAttempts++;
                try { StartCore(); }
                catch (ControllerException) { /* still gone — try again in 2 s */ }
            }
            Publish();
        });
    }

    // any VATSIM pilot or controller voice client (the name stays for API compatibility)
    private static bool DetectVPilot(IReadOnlyList<string> extra)
    {
        var all = System.Diagnostics.Process.GetProcesses();
        try
        {
            foreach (var p in all)
            {
                try { if (VatsimClients.IsVatsimClient(p.ProcessName, extra)) return true; }
                catch { /* process just ended */ }
            }
            return false;
        }
        finally
        {
            foreach (var p in all) p.Dispose();
        }
    }

    // ═══════════════════════════ status ═══════════════════════════

    private ControllerStatus BuildStatus() => new(
        _state, _engine.Bypass, _cfg.InputDeviceId, _cfg.OutputDeviceId, _vpilot, _ducking,
        _activePreset, _activePresetIsCustom,
        _state == EngineState.Running ? Math.Round(_engine.EstimatedLatencyMs) : 0,
        _reconnectAttempts, _lastError);

    private void Publish()
    {
        var s = BuildStatus();
        if (s == _status) return;
        _status = s;
        StatusChanged?.Invoke(s);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ControllerException(ErrorCodes.ShuttingDown, "PilotEars is shutting down");
    }

    private static bool SameId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    public void Dispose()
    {
        if (_disposed) return;
        _watchTimer.Dispose();
        _meterTimer.Dispose();
        _saveTimer.Dispose();
        try
        {
            _worker.Invoke(() =>
            {
                _disposed = true;
                StopCore();
                _ducker.Dispose();
                CancelPttCapture();
                _ptt.Dispose();
                _cfg.Save(_settingsPath);
            });
        }
        catch (ObjectDisposedException) { }
        _worker.Dispose();
        SpinWait.SpinUntil(() => Volatile.Read(ref _meterBusy) == 0, 500);   // a tick still running owns the source meter
        DropSourceMeter();
    }
}
