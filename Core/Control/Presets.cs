namespace PilotEars.Control;

public static class Presets
{
    public static readonly string[] BuiltinNames = { "VATSIM", "Live", "Aggressive", "Minimal" };

    /// <param name="Latency">NaN = leave the latency as it is.</param>
    public readonly record struct Mode(float Target, float Ceiling, float Release, float Lookahead, float Latency);

    // VATSIM: even levels for radio, but live talk needs a short delay (Thomas 09.12.2026):
    // look-ahead 10 ms and buffer 60 ms ≈ 70 ms in total. Until 2.0.1 it was 150/170 ≈ 320 ms,
    // late enough to step on transmissions that had already started.
    public static Mode? Builtin(string name) => name switch
    {
        "VATSIM" => new(-18f, -3f, 200f, 10f, 60f),
        "Live" => new(-15f, -3f, 50f, 5f, float.NaN),
        "Aggressive" => new(-12f, -3f, 30f, 5f, float.NaN),
        "Minimal" => new(-20f, -1f, 100f, 0f, float.NaN),
        _ => null,
    };

    /// <summary>The VATSIM mode up to 2.0.1 (≈ 320 ms delay).</summary>
    internal static readonly Mode OldVatsim = new(-18f, -3f, 200f, 150f, 170f);

    /// <summary>
    /// Once per settings file: still on the old VATSIM mode (all values untouched) → the new one.
    /// Anything hand-tuned stays, and so does whatever the user sets after this single check.
    /// Returns true when the settings changed (also when only the marker was set) and need saving.
    /// </summary>
    internal static bool MigrateOldVatsim(Settings s)
    {
        if (s.VatsimDelayMigrated) return false;
        s.VatsimDelayMigrated = true;
        if (Matches(s, OldVatsim) && s.LatencyMs == (int)OldVatsim.Latency)
        {
            var m = Builtin("VATSIM")!.Value;
            s.LimiterLookaheadMs = m.Lookahead;
            s.LatencyMs = (int)m.Latency;
        }
        return true;
    }

    internal static bool Matches(Settings s, Mode m) =>
        Math.Abs(s.NormalizerTargetDb - m.Target) < 0.01 && Math.Abs(s.LimiterCeilingDb - m.Ceiling) < 0.01 &&
        Math.Abs(s.LimiterReleaseMs - m.Release) < 0.5 && Math.Abs(s.LimiterLookaheadMs - m.Lookahead) < 0.5;

    internal static bool Matches(Settings s, PresetData p) =>
        Matches(s, new Mode(p.TargetDb, p.CeilingDb, p.ReleaseMs, p.LookaheadMs, float.NaN)) &&
        Math.Abs(s.Pan - p.Pan) < 0.01;
}
