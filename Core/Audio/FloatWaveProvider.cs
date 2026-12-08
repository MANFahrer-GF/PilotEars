using System.Runtime.InteropServices;
using NAudio.Wave;

namespace PilotEars.Audio;

// Presents a float ISampleProvider as raw bytes in an arbitrary 32-bit-float
// WaveFormat — including the device's own WAVE_FORMAT_EXTENSIBLE mix format,
// so WASAPI gets exactly what its mixer runs at and never has to convert.
public sealed class FloatWaveProvider : IWaveProvider
{
    private readonly ISampleProvider _source;
    public WaveFormat WaveFormat { get; }

    public FloatWaveProvider(ISampleProvider source, WaveFormat format)
    {
        if (format.BlockAlign != 4 * format.Channels || format.Channels != source.WaveFormat.Channels)
            throw new ArgumentException($"Format {format} does not match a {source.WaveFormat.Channels}-ch float source.");
        _source = source;
        WaveFormat = format;
    }

    public int Read(Span<byte> buffer)
    {
        int floats = buffer.Length / 4;
        var span = MemoryMarshal.Cast<byte, float>(buffer.Slice(0, floats * 4));
        int read = _source.Read(span);
        return read * 4;
    }
}
