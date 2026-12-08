namespace PilotEars.Control;

public static class Presets
{
    public static readonly string[] BuiltinNames = { "VATSIM", "Live", "Aggressive", "Minimal" };

    /// <param name="Latency">NaN = leave the latency as it is.</param>
    public readonly record struct Mode(float Target, float Ceiling, float Release, float Lookahead, float Latency);

    // VATSIM = reference values users confirmed for VATSIM radio.
    public static Mode? Builtin(string name) => name switch
    {
        "VATSIM" => new(-18f, -3f, 200f, 150f, 170f),
        "Live" => new(-15f, -3f, 50f, 5f, float.NaN),
        "Aggressive" => new(-12f, -3f, 30f, 5f, float.NaN),
        "Minimal" => new(-20f, -1f, 100f, 0f, float.NaN),
        _ => null,
    };

    internal static bool Matches(Settings s, Mode m) =>
        Math.Abs(s.NormalizerTargetDb - m.Target) < 0.01 && Math.Abs(s.LimiterCeilingDb - m.Ceiling) < 0.01 &&
        Math.Abs(s.LimiterReleaseMs - m.Release) < 0.5 && Math.Abs(s.LimiterLookaheadMs - m.Lookahead) < 0.5;

    internal static bool Matches(Settings s, PresetData p) =>
        Matches(s, new Mode(p.TargetDb, p.CeilingDb, p.ReleaseMs, p.LookaheadMs, float.NaN)) &&
        Math.Abs(s.Pan - p.Pan) < 0.01;
}
