using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PilotEars.Audio;

// The real-time chain:
//
//   loopback capture (vPilot's dummy device)
//     → CaptureBridge   (jitter buffer, clock-drift + sample-rate conversion, → mono)
//     → InputLevelTap   (input meter + Discord duck trigger)
//     → Normalizer      (AGC)
//     → Panner          (mono → stereo)
//     → BrickWallLimiter
//     → InputLevelTap   (output meter)
//     → ChannelMapper   (stereo → device channel layout, e.g. 7.1 headsets)
//     → WasapiPlayer    (in the output device's native mix format)
public sealed class AudioEngine : IDisposable
{
    private WasapiRecorder? _recorder;
    private WasapiPlayer? _player;
    private CaptureBridge? _bridge;
    private InputLevelTap? _inputTap;
    private Normalizer? _normalizer;
    private Panner? _panner;
    private BrickWallLimiter? _limiter;
    private InputLevelTap? _outputTap;

    private readonly object _gate = new();
    private bool _stopping;
    private int _generation;

    // settings remembered across restarts of the chain
    private float _targetDb = -18f, _ceilingDb = -1f, _releaseMs = 50f, _lookaheadMs = 5f, _pan;
    private bool _bypass;

    public bool IsRunning { get; private set; }

    /// <summary>
    /// Raised on a background thread when capture or playback stops without
    /// Stop() being called (device unplugged, Bluetooth asleep, driver reset…).
    /// </summary>
    public event Action<Exception?>? UnexpectedlyStopped;

    // ── live values for the UI ──────────────────────────────────────────
    public float CurrentInputPeak => _inputTap?.CurrentPeak ?? 0f;
    public float CurrentInputEnvelope => _inputTap?.CurrentEnvelope ?? 0f;
    public float CurrentOutputPeak => _outputTap?.CurrentPeak ?? 0f;
    public float TakeInputPeak() => _inputTap?.TakePeak() ?? 0f;
    public float TakeOutputPeak() => _outputTap?.TakePeak() ?? 0f;
    public float CurrentAgcGainDb => _normalizer?.CurrentGainDb ?? 0f;
    public float CurrentLimiterReductionDb => _limiter?.CurrentReductionDb ?? 0f;
    public bool IsReceiving => _bridge?.IsPlaying ?? false;

    // ── diagnostics ─────────────────────────────────────────────────────
    public CaptureBridge? Bridge => _bridge;
    public BrickWallLimiter? Limiter => _limiter;
    public string? InputFormatDescription { get; private set; }
    public string? OutputFormatDescription { get; private set; }

    /// <summary>End-to-end latency added by PilotEars, in ms (estimate).</summary>
    public double EstimatedLatencyMs =>
        (_bridge?.TargetMs ?? 0) + (_player?.LatencyMilliseconds ?? 0) + _lookaheadMs;

    public bool Bypass
    {
        get => _bypass;
        set
        {
            _bypass = value;
            if (_normalizer is not null) _normalizer.Bypass = value;
            if (_limiter is not null) _limiter.Bypass = value;
        }
    }

    public float Pan
    {
        get => _pan;
        set { _pan = value; if (_panner is not null) _panner.Pan = value; }
    }

    public float NormalizerTargetDb
    {
        set { _targetDb = value; if (_normalizer is not null) _normalizer.TargetDb = value; }
    }

    public float LimiterCeilingDb { set { _ceilingDb = value; _limiter?.SetCeilingDb(value); } }
    public float LimiterReleaseMs { set { _releaseMs = value; if (_limiter is not null) _limiter.ReleaseMs = value; } }
    public float LimiterLookaheadMs { set { _lookaheadMs = value; _limiter?.SetLookaheadMs(value); } }

    /// <param name="latencyMs">
    /// Total buffering budget. Roughly half goes to the jitter buffer between
    /// the two devices, half to the output device buffer.
    /// </param>
    public void Start(MMDevice inputDevice, MMDevice outputDevice, int latencyMs)
    {
        if (string.Equals(inputDevice.ID, outputDevice.ID, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source and output must be different devices (feedback loop).");

        Stop();
        lock (_gate)
        {
            try
            {
                latencyMs = Math.Clamp(latencyMs, 10, 500);
                // Device buffer ≥ 2 periods (shared mode ticks every 10 ms): with only
                // 1.5 periods, rare scheduling hiccups under load (a sim at 100 % CPU)
                // were audible as ~9 ms dropouts on HDMI outputs.
                int playerLatency = Math.Max(20, latencyMs / 2);
                // Bridge ≥ two capture packets (~10 ms each) plus headroom for a late
                // packet from the source; the PI controller keeps the fill steady.
                double bridgeTarget = Math.Max(25.0, latencyMs - playerLatency);

                // ── output: run in the device's native mix format ──
                WaveFormat mix;
                using (var probe = outputDevice.CreateAudioClient()) mix = probe.MixFormat;
                bool mixIsFloat32 = mix.BlockAlign == 4 * mix.Channels &&
                    (mix.Encoding == WaveFormatEncoding.IeeeFloat ||
                     (mix is WaveFormatExtensible ext && ext.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT));
                var outFormat = mixIsFloat32 ? mix : WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels);

                // ── capture: loopback of the source device ──
                _recorder = new WasapiRecorderBuilder()
                    .WithDevice(inputDevice)
                    .WithLoopbackCapture()
                    .WithSharedMode()
                    .WithMmcssThreadPriority("Pro Audio")
                    .Build();
                var inFormat = _recorder.WaveFormat;

                _bridge = new CaptureBridge(inFormat, outFormat.SampleRate, bridgeTarget);
                var bridge = _bridge;
                _recorder.DataAvailable += (buffer, flags, _, _) =>
                    bridge.Write(buffer, (flags & AudioClientBufferFlags.Silent) != 0);

                _inputTap = new InputLevelTap(_bridge);
                _normalizer = new Normalizer(_inputTap, targetDb: _targetDb) { Bypass = _bypass };
                _panner = new Panner(_normalizer, _pan);
                _limiter = new BrickWallLimiter(_panner, _ceilingDb, _lookaheadMs, _releaseMs) { Bypass = _bypass };
                _outputTap = new InputLevelTap(_limiter);
                var mapped = new ChannelMapper(_outputTap, outFormat.Channels);

                _player = new WasapiPlayerBuilder()
                    .WithDevice(outputDevice)
                    .WithSharedMode()
                    .WithEventSync()
                    .WithLatency(playerLatency)
                    .WithMmcssThreadPriority("Pro Audio")
                    .Build();
                _player.Init(new FloatWaveProvider(mapped, outFormat));

                int gen = ++_generation;
                _recorder.RecordingStopped += (_, e) => OnDeviceStopped(gen, e.Exception);
                _player.PlaybackStopped += (_, e) => OnDeviceStopped(gen, e.Exception);

                InputFormatDescription = $"{inFormat.SampleRate} Hz · {inFormat.Channels} ch · {inFormat.BitsPerSample} bit";
                OutputFormatDescription = $"{outFormat.SampleRate} Hz · {outFormat.Channels} ch";

                EnterLowLatencyGc();
                _recorder.StartRecording();
                _player.Play();
                IsRunning = true;
            }
            catch
            {
                StopLocked();
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_gate) StopLocked();
    }

    private void StopLocked()
    {
        if (!IsRunning && _recorder is null && _player is null) return;
        _stopping = true;
        try
        {
            try { _player?.Stop(); } catch { }
            try { _recorder?.StopRecording(); } catch { }
            try { _player?.Dispose(); } catch { }
            try { _recorder?.Dispose(); } catch { }
        }
        finally { _stopping = false; }
        _player = null;
        _recorder = null;
        _bridge = null;
        _inputTap = null;
        _outputTap = null;
        _normalizer = null;
        _panner = null;
        _limiter = null;
        IsRunning = false;
        LeaveLowLatencyGc();
    }

    // A blocking gen2 garbage collection pauses every .NET thread, the audio
    // callbacks included. Measured on real hardware: about 30 ms, which is an
    // audible dropout. SustainedLowLatency keeps gen2 collections in the background
    // while audio runs.
    private System.Runtime.GCLatencyMode? _previousGcMode;
    private void EnterLowLatencyGc()
    {
        if (_previousGcMode is not null) return;
        _previousGcMode = System.Runtime.GCSettings.LatencyMode;
        try { System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency; } catch { }
    }
    private void LeaveLowLatencyGc()
    {
        if (_previousGcMode is not { } mode) return;
        try { System.Runtime.GCSettings.LatencyMode = mode; } catch { }
        _previousGcMode = null;
    }

    private void OnDeviceStopped(int gen, Exception? ex)
    {
        if (_stopping || gen != _generation || !IsRunning) return;
        UnexpectedlyStopped?.Invoke(ex);
    }

    public void Dispose() => Stop();
}
