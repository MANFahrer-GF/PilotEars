using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PilotEars.Audio;

// A short, friendly two-note chime on a device, so the user can check in one
// click that the headset is the right one (setup card → "Test tone").
public static class TestTone
{
    public static async Task PlayAsync(MMDevice device, float volumeDb = -20f)
    {
        WaveFormat fmt;
        using (var client = device.CreateAudioClient())
            fmt = client.MixFormat;
        if (fmt.Encoding != WaveFormatEncoding.IeeeFloat &&
            !(fmt is WaveFormatExtensible ext && ext.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT))
            fmt = WaveFormat.CreateIeeeFloatWaveFormat(fmt.SampleRate, fmt.Channels);

        var chime = new Chime(fmt.SampleRate, fmt.Channels, MathF.Pow(10, volumeDb / 20f));
        using var player = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode().WithLatency(60).Build();
        player.Init(new FloatWaveProvider(chime, fmt));
        player.Play();
        await Task.Delay(chime.DurationMs + 150);
        player.Stop();
    }

    private sealed class Chime : ISampleProvider
    {
        private readonly int _rate, _channels;
        private readonly float _amp;
        private long _n;
        public Chime(int rate, int channels, float amp)
        {
            _rate = rate; _channels = channels; _amp = amp;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        }
        public WaveFormat WaveFormat { get; }
        public int DurationMs => 700;

        public int Read(Span<float> buffer)
        {
            int frames = buffer.Length / _channels;
            for (int f = 0; f < frames; f++, _n++)
            {
                double t = (double)_n / _rate;
                // two notes (E5 → A5), each with a soft bell envelope
                float s = Note(t, 0.0, 659.25) + Note(t, 0.22, 880.0);
                for (int c = 0; c < _channels; c++) buffer[f * _channels + c] = s * _amp;
            }
            return frames * _channels;
        }

        private static float Note(double t, double start, double freq)
        {
            double u = t - start;
            if (u < 0 || u > 0.48) return 0f;
            double env = Math.Min(1, u / 0.008) * Math.Exp(-u * 7);
            return (float)(env * (Math.Sin(2 * Math.PI * freq * u) + 0.25 * Math.Sin(4 * Math.PI * freq * u)));
        }
    }
}
