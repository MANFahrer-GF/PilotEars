namespace PilotEars.Audio;

// Pure bookkeeping for ducking one or more volume controls (per-app session
// volumes, device master volumes). No COM in here, so it is unit-testable.
//
// Rules:
//  • The first time a control is seen, its current volume is the "original".
//  • While ducking, target = original × (1 − duck × amount). Writes smaller
//    than 0.005 are skipped (avoid hammering the audio service).
//  • Back at idle: if the control still sits at the value WE last wrote, snap
//    back to the exact original (this used to leave a ≤0.5 % residue per
//    transmission → Discord drifted quieter over a long session). If it differs
//    from our last write, the user moved the slider → adopt it as new original.
public sealed class DuckVolumeTracker<TKey> where TKey : notnull
{
    public const float IdleThreshold = 0.005f;
    private const float WriteEpsilon = 0.005f;
    private const float OwnWriteTolerance = 0.01f;

    private readonly Dictionary<TKey, float> _original = new();
    private readonly Dictionary<TKey, float> _applied = new();

    public IReadOnlyDictionary<TKey, float> Originals => _original;
    public bool HasPendingDuck => _applied.Count > 0;

    /// <returns>The volume to write now, or null when nothing needs writing.</returns>
    public float? Update(TKey key, float currentVolume, float duck, float amount)
    {
        bool idle = duck < IdleThreshold;

        if (!_original.TryGetValue(key, out var original))
        {
            original = currentVolume;
            _original[key] = original;
        }
        else if (idle)
        {
            if (_applied.Remove(key, out var applied))
            {
                if (MathF.Abs(currentVolume - applied) <= OwnWriteTolerance)
                    return MathF.Abs(currentVolume - original) > 0.0001f ? original : null;
                _original[key] = currentVolume;   // user changed it meanwhile
                return null;
            }
            _original[key] = currentVolume;       // track manual changes while idle
            return null;
        }

        if (idle) return null;

        float target = Math.Clamp(original * (1f - duck * amount), 0f, 1f);
        if (MathF.Abs(currentVolume - target) > WriteEpsilon)
        {
            _applied[key] = target;
            return target;
        }
        return null;
    }

    public bool TryGetOriginal(TKey key, out float original) => _original.TryGetValue(key, out original);

    public void Forget(TKey key)
    {
        _original.Remove(key);
        _applied.Remove(key);
    }

    public void Clear()
    {
        _original.Clear();
        _applied.Clear();
    }
}
