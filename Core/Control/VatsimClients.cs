namespace PilotEars.Control;

/// <summary>
/// Programs whose radio audio PilotEars can polish: VATSIM pilot clients and
/// controller voice clients. "Start automatically" reacts to any of them.
/// Matched on the Windows process name (the exe name without ".exe").
/// </summary>
public static class VatsimClients
{
    // Prefix matches: names that may carry a version or a suffix.
    private static readonly string[] Prefixes =
    {
        "vPilot", "xPilot",                 // pilots (MSFS/P3D, X-Plane)
        "swiftgui", "swiftcore",            // pilots (swift: FS9, FlightGear, ...)
        "TrackAudio",                       // controllers: AFV voice for EuroScope, VRC, ...
        "AudioForVATSIM", "Audio For VATSIM", "AFV-Standalone", // controllers: original AFV standalone client
        "VectorAudio", "vector_audio",      // controllers: VectorAudio
        "vatSys",                           // controllers: vatSys (voice built in)
    };

    // Exact matches: names too short or generic for a prefix test.
    private static readonly string[] Exact =
    {
        "CRC",                              // controllers: Consolidated Radar Client (voice built in)
        "vacs", "vacs-client",              // controllers: vACS controller-to-controller calls
    };

    /// <summary>Display list for help texts.</summary>
    public const string Names = "vPilot, xPilot, swift, TrackAudio, Audio for VATSIM, VectorAudio, vatSys, CRC, vACS";

    /// <summary>"C:\\Tools\\MyRadio.exe" or "MyRadio.exe" → "MyRadio" (the Windows process name).</summary>
    public static string NormalizeProgram(string? pathOrName)
    {
        var name = (pathOrName ?? "").Trim().Trim('"');
        name = Path.GetFileName(name);
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Trim();
    }

    /// <summary>
    /// A hand-edited list made usable: names normalized, invalid ones and
    /// duplicates dropped, at most 20 – so it always passes validation.
    /// </summary>
    public static List<string> Clean(IEnumerable<string?>? names)
    {
        var result = new List<string>();
        foreach (var raw in names ?? Array.Empty<string?>())
        {
            var n = NormalizeProgram(raw);
            if (n.Length is 0 or > 64 || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            if (result.Contains(n, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(n);
            if (result.Count == 20) break;
        }
        return result;
    }

    /// <param name="extra">Programs the user added (process names, exact match).</param>
    public static bool IsVatsimClient(string processName, IEnumerable<string>? extra = null)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        if (extra is not null)
            foreach (var x in extra)
                if (string.Equals(processName, x, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var p in Prefixes)
            if (processName.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var e in Exact)
            if (string.Equals(processName, e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
