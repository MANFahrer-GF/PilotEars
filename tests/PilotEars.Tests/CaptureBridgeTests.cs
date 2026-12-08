using System.Buffers.Binary;
using NAudio.Wave;
using PilotEars.Audio;
using Xunit;
using Xunit.Abstractions;

namespace PilotEars.Tests;

public class CaptureBridgeTests
{
    private readonly ITestOutputHelper _log;
    public CaptureBridgeTests(ITestOutputHelper log) => _log = log;

    /// <summary>
    /// Simulates two independent device clocks: the producer delivers 10 ms
    /// capture packets at inRate × (1 + ppm), the consumer pulls `outBlock`
    /// frames per period at outRate. Time is simulated, not real.
    /// </summary>
    private sealed class SimClock
    {
        public double Now;
        public double Get() => Now;
    }

    private static CaptureBridge NewBridge(SimClock clock, int inRate, int channels, int outRate, double targetMs)
        => new(WaveFormat.CreateIeeeFloatWaveFormat(inRate, channels), outRate, targetMs, clock.Get);

    private static float[] Simulate(CaptureBridge bridge, SimClock clock, int inRate, int inChannels, double ppm,
                                    double seconds, double freq, int outRate, int outBlock = 480,
                                    Func<int, int>? packetJitter = null, Action<double>? onPull = null)
    {
        var output = new List<float>((int)(outRate * seconds) + outBlock);
        double producerRate = inRate * (1 + ppm * 1e-6);
        double tIn = 0, tOut = 0;
        long inFrame = 0;
        int packet = inRate / 100;
        int nextFrames = 0;
        var outBuf = new float[outBlock];
        double outPeriod = outBlock / (double)outRate;

        while (tOut < seconds)
        {
            // deliver every capture packet completed before this pull
            while (true)
            {
                if (nextFrames == 0) nextFrames = packetJitter?.Invoke(packet) ?? packet;
                double done = tIn + nextFrames / producerRate;
                if (done > tOut) break;

                var buf = new float[nextFrames * inChannels];
                for (int i = 0; i < nextFrames; i++)
                {
                    float v = 0.5f * (float)Math.Sin(2 * Math.PI * freq * (inFrame + i) / inRate);
                    for (int c = 0; c < inChannels; c++) buf[i * inChannels + c] = v;
                }
                inFrame += nextFrames;
                clock.Now = done;
                bridge.WriteFloat(buf);
                tIn = done;
                nextFrames = 0;
            }
            clock.Now = tOut;
            bridge.Read(outBuf);
            output.AddRange(outBuf);
            onPull?.Invoke(tOut);
            tOut += outPeriod;
        }
        return output.ToArray();
    }

    [Theory]
    [InlineData(48000, 48000)]
    [InlineData(48000, 44100)]   // vPilot device 48 k → Logitech G733 44.1 k
    [InlineData(44100, 48000)]
    [InlineData(96000, 48000)]
    public void Converts_sample_rate_cleanly(int inRate, int outRate)
    {
        var clock = new SimClock();
        var bridge = NewBridge(clock, inRate, 2, outRate, 25);
        var outp = Simulate(bridge, clock, inRate, 2, 0, 6, 1000, outRate, outBlock: outRate / 100);
        var steady = outp.AsSpan(outRate * 2, outRate * 3);

        double f = Signal.Frequency(steady, outRate);
        double snr = Signal.SineSnrDb(steady, f, outRate);
        _log.WriteLine($"{inRate}->{outRate}: f={f:F3} Hz, SNR={snr:F1} dB, rms={Signal.Db(Signal.Rms(steady)):F2} dBFS");

        Assert.InRange(f, 999.0, 1001.0);
        Assert.True(snr > 55, $"SNR {snr:F1} dB");
        Assert.InRange(Signal.Db(Signal.Rms(steady)), -9.2, -8.8);   // 0.5 peak sine = -9.03 dBFS
        Assert.True(bridge.Underruns <= 1, $"underruns {bridge.Underruns}");
        Assert.True(Signal.LongestSilentRun(steady) <= 3, "dropout in steady state");
    }

    [Theory]
    [InlineData(+300)]
    [InlineData(-300)]
    [InlineData(+2000)]
    [InlineData(-2000)]
    public void Clock_drift_is_absorbed_without_dropouts(double ppm)
    {
        const int rate = 48000;
        var clock = new SimClock();
        var bridge = NewBridge(clock, rate, 2, rate, 25);
        var corrections = new List<double>();
        double minFill = double.MaxValue, maxFill = 0;
        // 10 simulated minutes; statistics over the last 5
        var outp = Simulate(bridge, clock, rate, 2, ppm, 600, 997, rate, onPull: t =>
        {
            if (t < 300) return;
            corrections.Add(bridge.DriftCorrectionPpm);
            minFill = Math.Min(minFill, bridge.AverageBufferedMs);
            maxFill = Math.Max(maxFill, bridge.AverageBufferedMs);
        });

        double mean = corrections.Average();
        double wobble = corrections.Max(c => Math.Abs(c - mean));
        _log.WriteLine($"ppm={ppm}: fill {minFill:F1}..{maxFill:F1} ms (target {bridge.TargetMs:F1}), " +
                       $"learned={mean:F0} ppm ±{wobble:F0}, underruns={bridge.Underruns}, " +
                       $"resyncs={bridge.Resyncs}, drops={bridge.OverflowDrops}");

        // latency stays put — no creep in either direction …
        Assert.InRange(minFill, bridge.TargetMs * 0.6, bridge.TargetMs * 1.6);
        Assert.InRange(maxFill, bridge.TargetMs * 0.6, bridge.TargetMs * 1.6);
        // … nothing dropped or resynced, at most the initial prime counted
        Assert.Equal(0, bridge.Resyncs);
        Assert.Equal(0, bridge.OverflowDrops);
        Assert.True(bridge.Underruns <= 1, $"underruns {bridge.Underruns}");
        // the controller learned the real drift …
        Assert.InRange(mean, ppm - Math.Abs(ppm) * 0.1 - 5, ppm + Math.Abs(ppm) * 0.1 + 5);
        // … and holds it steadily (≤ 200 ppm ≈ 0.35 cent pitch wobble — inaudible)
        Assert.True(wobble < 200, $"pitch wobble ±{wobble:F0} ppm");
        // and the audio after settling is a continuous clean tone
        var lastMinute = outp.AsSpan(outp.Length - rate * 60);
        Assert.True(Signal.LongestSilentRun(lastMinute) <= 3);
        // pitch follows the SOURCE device's clock (that's physically correct)
        double expectedF = 997 * (1 + ppm * 1e-6);
        Assert.InRange(Signal.Frequency(lastMinute, rate), expectedF - 0.2, expectedF + 0.2);
    }

    [Fact]
    public void Survives_irregular_capture_packets()
    {
        const int rate = 48000;
        var rnd = new Random(7);
        var clock = new SimClock();
        var bridge = NewBridge(clock, rate, 2, rate, 30);
        var outp = Simulate(bridge, clock, rate, 2, 150, 30, 1000, rate, outBlock: 441,
                            packetJitter: p => rnd.Next(p / 2, p * 3 / 2));
        Assert.True(bridge.Underruns <= 1, $"underruns {bridge.Underruns}");
        Assert.True(Signal.LongestSilentRun(outp.AsSpan(rate * 2)) <= 3, "dropout");
        // after the drift is learned: a clean, steady tone despite packet jitter
        var late = outp.AsSpan(rate * 22, rate * 5);
        double f = Signal.Frequency(late, rate);
        double snr = Signal.SineSnrDb(late, f, rate);
        _log.WriteLine($"jitter: f={f:F3} Hz, SNR={snr:F1} dB, underruns={bridge.Underruns}");
        Assert.True(snr > 50, $"SNR {snr:F1} dB");
    }

    [Fact]
    public void Decodes_pcm16_pcm24_and_float_identically()
    {
        const int rate = 48000, frames = 4800;
        var sine = Signal.Sine(frames, 2, rate, 1000, 0.5f);
        var results = new List<float[]>();

        foreach (var bits in new[] { 16, 24, 32 })
        {
            WaveFormat fmt = bits == 32 ? WaveFormat.CreateIeeeFloatWaveFormat(rate, 2) : new WaveFormat(rate, bits, 2);
            int bps = bits / 8;
            var bytes = new byte[sine.Length * bps];
            for (int i = 0; i < sine.Length; i++)
            {
                var dst = bytes.AsSpan(i * bps, bps);
                switch (bits)
                {
                    case 16: BinaryPrimitives.WriteInt16LittleEndian(dst, (short)(sine[i] * 32767)); break;
                    case 24:
                        int v = (int)(sine[i] * 8388607);
                        dst[0] = (byte)v; dst[1] = (byte)(v >> 8); dst[2] = (byte)(v >> 16); break;
                    default: BinaryPrimitives.WriteSingleLittleEndian(dst, sine[i]); break;
                }
            }
            var bridge = new CaptureBridge(fmt, rate, 90, () => 0);
            bridge.Write(bytes);
            var outp = new float[frames - 1000];
            bridge.Read(outp);
            results.Add(outp);
        }

        // after the fade-in, all three decode to the same waveform
        for (int i = 600; i < results[0].Length; i++)
        {
            Assert.True(Math.Abs(results[2][i] - results[0][i]) < 2e-4, $"pcm16 @{i}");   // 16-bit quantisation
            Assert.True(Math.Abs(results[2][i] - results[1][i]) < 1e-6, $"pcm24 @{i}");
        }
    }

    [Fact]
    public void Multichannel_input_is_downmixed_and_silent_flag_gives_zeros()
    {
        const int rate = 48000;
        var fmt = new WaveFormatExtensible(rate, 32, 8);   // float 7.1
        var bridge = new CaptureBridge(fmt, rate, 90, () => 0);
        var frames = 4800;
        var buf = new float[frames * 8];
        for (int i = 0; i < frames; i++) buf[i * 8] = 0.8f;   // only FL carries signal
        bridge.WriteFloat(buf);
        var outp = new float[2000];
        bridge.Read(outp);
        Assert.Equal(0.1f, outp[1500], 5);   // 0.8 / 8

        // silent-flagged packet: contents are garbage by spec → must output zeros
        var garbage = Enumerable.Repeat(0.9f, frames * 8).ToArray();
        var b2 = new CaptureBridge(fmt, rate, 90);
        b2.WriteFloat(garbage, silent: true);
        var o2 = new float[2000];
        b2.Read(o2);
        Assert.All(o2, v => Assert.Equal(0f, v));
    }

    [Fact]
    public void Primes_before_playing_and_fades_in_after_a_gap()
    {
        const int rate = 48000;
        var bridge = new CaptureBridge(WaveFormat.CreateIeeeFloatWaveFormat(rate, 1), rate, 20);
        var outp = new float[480];

        // less than the 20 ms target buffered → silence, not a stutter
        bridge.WriteFloat(Enumerable.Repeat(0.5f, 480).ToArray());
        bridge.Read(outp);
        Assert.All(outp, v => Assert.Equal(0f, v));

        // enough → starts with a 5 ms fade, no click
        bridge.WriteFloat(Enumerable.Repeat(0.5f, 960).ToArray());
        bridge.Read(outp);
        Assert.True(bridge.IsPlaying);
        Assert.True(outp[0] < 0.01f, $"first sample {outp[0]} clicks");
        Assert.Equal(0.5f, outp[300], 4);
    }
}
