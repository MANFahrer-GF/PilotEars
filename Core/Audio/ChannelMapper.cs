using NAudio.Wave;

namespace PilotEars.Audio;

// Maps the stereo processing chain onto whatever channel layout the output
// device's mixer runs at (headsets like the Logitech G733 present 7.1 = 8 ch).
// Front-left/right get L/R, every other channel stays silent; a mono device
// gets (L+R)/2.
public sealed class ChannelMapper : ISampleProvider
{
    private readonly ISampleProvider _source;   // stereo
    private readonly int _outChannels;
    private float[] _stereo = Array.Empty<float>();

    public WaveFormat WaveFormat { get; }

    public ChannelMapper(ISampleProvider stereoSource, int outChannels)
    {
        if (stereoSource.WaveFormat.Channels != 2)
            throw new ArgumentException("ChannelMapper expects a stereo source.");
        _source = stereoSource;
        _outChannels = Math.Max(1, outChannels);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(stereoSource.WaveFormat.SampleRate, _outChannels);
    }

    public int Read(Span<float> buffer)
    {
        if (_outChannels == 2) return _source.Read(buffer);

        int frames = buffer.Length / _outChannels;
        if (_stereo.Length < frames * 2) _stereo = new float[frames * 2];
        int read = _source.Read(_stereo.AsSpan(0, frames * 2));
        int framesRead = read / 2;

        if (_outChannels == 1)
        {
            for (int f = 0; f < framesRead; f++)
                buffer[f] = 0.5f * (_stereo[f * 2] + _stereo[f * 2 + 1]);
            return framesRead;
        }

        var outSpan = buffer.Slice(0, framesRead * _outChannels);
        outSpan.Clear();
        for (int f = 0; f < framesRead; f++)
        {
            outSpan[f * _outChannels] = _stereo[f * 2];
            outSpan[f * _outChannels + 1] = _stereo[f * 2 + 1];
        }
        return framesRead * _outChannels;
    }
}
