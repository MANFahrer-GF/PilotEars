using System.Text.Json;
using System.Text.Json.Nodes;

namespace PilotEars.Control;

/// <summary>
/// Limits for every setting (the same ranges as the window's sliders) and the
/// JSON form used by the pipe. Out-of-range values are rejected, never clamped.
/// </summary>
public static class ConfigRules
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static JsonObject ToJson(Settings s) => JsonSerializer.SerializeToNode(s, Json)!.AsObject();

    /// <summary>Config field that lives in Windows' Run key, not in settings.json.</summary>
    public const string StartWithWindows = "startWithWindows";

    /// <summary>Stored in settings.json but not part of the API: never shown, never set from outside.</summary>
    public static readonly string[] InternalFields = { "vatsimDelayMigrated", "pttDeviceName" };

    /// <summary>True for a field of <see cref="InternalFields"/> (any letter case).</summary>
    public static bool IsInternal(string key) => InternalFields.Any(f => string.Equals(f, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Current settings with the fields of <paramref name="patch"/> replaced.</summary>
    public static Settings Merge(Settings current, JsonObject patch)
    {
        var obj = ToJson(current);   // internal fields come along from the current settings
        foreach (var (key, value) in patch)
        {
            if (IsInternal(key)) throw new ControllerException(ErrorCodes.InvalidValue, $"unknown setting '{key}'");
            var name = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                       ?? throw new ControllerException(ErrorCodes.InvalidValue, $"unknown setting '{key}'");
            obj[name] = value?.DeepClone();
        }
        try
        {
            return obj.Deserialize<Settings>(Json) ?? throw new JsonException("null");
        }
        catch (JsonException ex)
        {
            throw new ControllerException(ErrorCodes.InvalidValue, "wrong type: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Checks only what changed: an old settings file with values outside today's
    /// ranges keeps working until the user touches that value.
    /// </summary>
    internal static void Validate(Settings old, Settings next, Func<string, bool> deviceExists)
    {
        Range("latencyMs", old.LatencyMs, next.LatencyMs, 10, 200);
        Range("normalizerTargetDb", old.NormalizerTargetDb, next.NormalizerTargetDb, Presets.MinTargetDb, Presets.AcceptedMaxTargetDb);
        Range("limiterCeilingDb", old.LimiterCeilingDb, next.LimiterCeilingDb, -24, 0);
        Range("limiterReleaseMs", old.LimiterReleaseMs, next.LimiterReleaseMs, 5, 500);
        Range("limiterLookaheadMs", old.LimiterLookaheadMs, next.LimiterLookaheadMs, 0, 200);
        Range("pan", old.Pan, next.Pan, -1, 1);
        Range("duckAmount", old.DuckAmount, next.DuckAmount, 0, 1);
        Range("duckThreshold", old.DuckThreshold, next.DuckThreshold, 3e-4, 0.6);   // −70…−5 dB, like the slider
        Range("duckAttackMs", old.DuckAttackMs, next.DuckAttackMs, 1, 2000);
        Range("duckReleaseMs", old.DuckReleaseMs, next.DuckReleaseMs, 1, 10000);
        Range("pttDuckAmount", old.PttDuckAmount, next.PttDuckAmount, 0, 1);
        if (!string.IsNullOrEmpty(next.PttBinding) && next.PttBinding != old.PttBinding
            && !Input.PttBinding.TryParse(next.PttBinding, out _))
            throw Invalid("pttBinding", "must be \"key:<vk>\", \"mouse:<vk>\", \"joy:<guid>:<button>\", \"capture\" or null");

        if (next.Language != old.Language && next.Language is not ("DE" or "EN"))
            throw Invalid("language", "must be \"DE\" or \"EN\"");

        Device("inputDeviceId", old.InputDeviceId, next.InputDeviceId, deviceExists);
        Device("outputDeviceId", old.OutputDeviceId, next.OutputDeviceId, deviceExists);
        Device("discordSourceDeviceId", old.DiscordSourceDeviceId, next.DiscordSourceDeviceId, deviceExists);

        if (next.ExtraClientPrograms is null) throw Invalid("extraClientPrograms", "must be a list");
        if (old.ExtraClientPrograms is null || !next.ExtraClientPrograms.SequenceEqual(old.ExtraClientPrograms))
        {
            if (next.ExtraClientPrograms.Count > 20) throw Invalid("extraClientPrograms", "at most 20 programs");
            foreach (var n in next.ExtraClientPrograms)
                if (string.IsNullOrWhiteSpace(n) || n.Length > 64 || n != VatsimClients.NormalizeProgram(n)
                    || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw Invalid("extraClientPrograms", "each entry is an exe name without path and without \".exe\" (1–64 characters)");
            if (next.ExtraClientPrograms.Distinct(StringComparer.OrdinalIgnoreCase).Count() != next.ExtraClientPrograms.Count)
                throw Invalid("extraClientPrograms", "names must be unique");
        }

        // null would silently delete every preset: refuse it
        if (next.CustomPresets is null) throw Invalid("customPresets", "must be a list");
        old.CustomPresets ??= new();
        // Only new or edited presets are checked: an old entry from an earlier
        // version must not block saving or deleting other presets.
        foreach (var p in next.CustomPresets)
        {
            if (p is not null && old.CustomPresets.Any(o => SamePreset(o, p))) continue;
            {
                if (p is null || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 40)
                    throw Invalid("customPresets", "every preset needs a name (1–40 characters)");
                Range("customPresets.targetDb", double.NaN, p.TargetDb, Presets.MinTargetDb, Presets.AcceptedMaxTargetDb);
                Range("customPresets.ceilingDb", double.NaN, p.CeilingDb, -24, 0);
                Range("customPresets.releaseMs", double.NaN, p.ReleaseMs, 5, 500);
                Range("customPresets.lookaheadMs", double.NaN, p.LookaheadMs, 0, 200);
                Range("customPresets.pan", double.NaN, p.Pan, -1, 1);
            }
        }
        if (next.CustomPresets.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)
            && !old.CustomPresets.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            throw Invalid("customPresets", "preset names must be unique");
    }

    private static bool SamePreset(PresetData? a, PresetData b) =>
        a is not null && a.Name == b.Name && a.TargetDb.Equals(b.TargetDb) && a.CeilingDb.Equals(b.CeilingDb) &&
        a.ReleaseMs.Equals(b.ReleaseMs) && a.LookaheadMs.Equals(b.LookaheadMs) && a.Pan.Equals(b.Pan);

    private static void Range(string name, double old, double value, double min, double max)
    {
        if (value.Equals(old)) return;
        if (!double.IsFinite(value) || value < min - 1e-9 || value > max + 1e-9)
            throw Invalid(name, $"must be between {min} and {max}");
    }

    private static void Device(string name, string? old, string? value, Func<string, bool> exists)
    {
        if (string.IsNullOrEmpty(value) || string.Equals(old, value, StringComparison.OrdinalIgnoreCase)) return;
        if (!exists(value))
            throw new ControllerException(ErrorCodes.DeviceNotFound, $"{name}: no active playback device with this id");
    }

    private static ControllerException Invalid(string name, string why) =>
        new(ErrorCodes.InvalidValue, $"{name} {why}");
}
