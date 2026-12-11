namespace PilotEars.Control;

/// <summary>Fixed, untranslated error codes: clients map them to their own texts.</summary>
public static class ErrorCodes
{
    public const string NoDevices = "no_devices";             // source or output not chosen yet
    public const string SameDevice = "same_device";           // source == output (feedback loop)
    public const string DeviceNotFound = "device_not_found";  // device id unknown or unplugged
    public const string DeviceLost = "device_lost";           // device vanished while running
    public const string AlreadyRunning = "already_running";
    public const string StartFailed = "start_failed";         // the driver refused the stream
    public const string InvalidValue = "invalid_value";
    public const string PresetNotFound = "preset_not_found";
    public const string DiscordNotFound = "discord_not_found";
    public const string BadRequest = "bad_request";
    public const string UnknownCommand = "unknown_command";
    public const string ShuttingDown = "shutting_down";
    public const string Internal = "internal_error";
}

public sealed class ControllerException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
}

public enum EngineState { Off, Running, Reconnecting }

public sealed record DeviceInfo(string Id, string Name, bool IsDefault);

public sealed record ControllerError(string Code, string Message);

/// <summary>A consistent picture of the controller; equal records = nothing changed.</summary>
public sealed record ControllerStatus(
    EngineState State,
    bool Bypass,
    string? InputDeviceId,
    string? OutputDeviceId,
    bool VPilotDetected,
    bool DuckingActive,
    string? ActivePreset,
    bool ActivePresetIsCustom,
    double LatencyMs,
    int ReconnectAttempts,
    ControllerError? LastError)
{
    public bool Running => State == EngineState.Running;
}

/// <summary>
/// What the window shows besides the status (getStatus "details"): Discord detection,
/// whether vPilot's audio reaches the source device (also while switched off) and the
/// audio chain. <see cref="Engine"/> is null while the audio is off.
/// </summary>
public sealed record ControllerDetails(DiscordInfo Discord, bool SourceSignal, double SourcePeakDb, EngineDiagnostics? Engine, PttInfo Ptt);

/// <summary>
/// 2.0.4: the radio push-to-talk key PilotEars watches. Kind "key" / "mouse" /
/// "joystick" or null; KeyName = Windows' name of a keyboard key; Device = the
/// joystick's name; Button counts from 1; Pressed = held right now.
/// </summary>
public sealed record PttInfo(string? Binding, string? Kind, int? Code, string? KeyName, string? Device, int? Button, bool Pressed, bool Capturing);

/// <summary>Discord as the ducker last saw it; <see cref="SeenApps"/> lists the apps playing sound.</summary>
public sealed record DiscordInfo(bool Found, string DeviceNames, int Sessions, bool Ducking, string SeenApps);

/// <summary>Formats and the capture bridge of the running chain.</summary>
public sealed record EngineDiagnostics(string InputFormat, string OutputFormat, double BufferedMs, double TargetMs, double DriftPpm, long Underruns);

/// <summary>
/// Levels in dBFS (floor −120, never infinite), gain/reduction in dB
/// (reduction ≤ 0), Discord level as the remaining volume factor 0..1.
/// </summary>
public readonly record struct MeterSnapshot(
    float InPeakDb, float InEnvDb, float AgcGainDb, float LimiterReductionDb, float OutPeakDb, float DiscordLevel)
{
    public const float FloorDb = -120f;
    public static MeterSnapshot Silent => new(FloorDb, FloorDb, 0, 0, FloorDb, 1);

    public static float ToDb(float linear) =>
        linear <= 1e-6f || !float.IsFinite(linear) ? FloorDb : MathF.Max(FloorDb, 20f * MathF.Log10(linear));

    // Max-hold for peaks, deepest limiting, quietest Discord, newest AGC gain.
    public static MeterSnapshot Merge(in MeterSnapshot a, in MeterSnapshot b) => new(
        MathF.Max(a.InPeakDb, b.InPeakDb), MathF.Max(a.InEnvDb, b.InEnvDb), b.AgcGainDb,
        MathF.Min(a.LimiterReductionDb, b.LimiterReductionDb), MathF.Max(a.OutPeakDb, b.OutPeakDb),
        MathF.Min(a.DiscordLevel, b.DiscordLevel));
}

/// <summary>
/// One consumer's view of the 30 Hz meter stream: collects everything since its
/// last <see cref="Take"/>, so a slower reader never misses a peak.
/// </summary>
public sealed class MeterTap : IDisposable
{
    private readonly object _lock = new();
    private readonly Action<MeterTap> _onDispose;
    private MeterSnapshot _acc;
    private bool _has;

    internal MeterTap(Action<MeterTap> onDispose) => _onDispose = onDispose;

    internal void Add(in MeterSnapshot s)
    {
        lock (_lock)
        {
            _acc = _has ? MeterSnapshot.Merge(_acc, s) : s;
            _has = true;
        }
    }

    /// <summary>Everything since the last call, or null if no new frame arrived.</summary>
    public MeterSnapshot? Take()
    {
        lock (_lock)
        {
            if (!_has) return null;
            _has = false;
            return _acc;
        }
    }

    public void Dispose() => _onDispose(this);
}

public sealed record DiscordDetection(string DeviceId, string DeviceNames, string Mechanism);
