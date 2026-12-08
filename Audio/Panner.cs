using NAudio.Wave;

namespace PilotEars.Audio;

// Constant-power pan. Sums the input to mono, then places it in the stereo
// field. Pan: -1 (full left) … 0 (center) … +1 (full right). Output is stereo.
public sealed class Panner : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _srcChannels;
    private float[] _srcBuffer = Array.Empty<float>();

    private volatile float _pan;
    private volatile float _gainL = 0.70710677f;
    private volatile float _gainR = 0.70710677f;

    public WaveFormat WaveFormat { get; }

    public float Pan
    {
        get => _pan;
        set
        {
            var p = Math.Clamp(value, -1f, 1f);
            _pan = p;
            var angle = (p + 1f) * (MathF.PI / 4f);
            _gainL = MathF.Cos(angle);
            _gainR = MathF.Sin(angle);
        }
    }

    public Panner(ISampleProvider source, float pan = 0f)
    {
        _source = source;
        _srcChannels = source.WaveFormat.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        Pan = pan;
    }

    public int Read(Span<float> buffer)
    {
        int frames = buffer.Length / 2;
        int needed = frames * _srcChannels;
        if (_srcBuffer.Length < needed) _srcBuffer = new float[needed];

        int read = _source.Read(_srcBuffer.AsSpan(0, needed));
        int framesRead = read / _srcChannels;
        float gL = _gainL, gR = _gainR;
        float inv = 1f / _srcChannels;

        for (int f = 0; f < framesRead; f++)
        {
            float mono = 0f;
            int si = f * _srcChannels;
            for (int c = 0; c < _srcChannels; c++) mono += _srcBuffer[si + c];
            mono *= inv;
            buffer[f * 2] = mono * gL;
            buffer[f * 2 + 1] = mono * gR;
        }
        return framesRead * 2;
    }
}
