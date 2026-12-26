using System.Buffers.Binary;
using DLNACast.Core.Audio;

namespace DLNACast.Tests;

public sealed class AudioSpectrumMonitorTests
{
    private const int SampleRate = 48_000;
    private const int SampleCount = 1_024;

    [Fact]
    public void SilenceProducesZeroLevelsAcrossAllBands()
    {
        var monitor = new AudioSpectrumMonitor(minIntervalMilliseconds: 0);
        var silence = new byte[SampleCount * 4];

        monitor.AnalyzePcm16Stereo(silence, SampleRate, bypassRateLimit: true);

        Span<float> levels = stackalloc float[AudioSpectrumMonitor.BandCount];
        monitor.CopyLevels(levels);

        for (var i = 0; i < levels.Length; i++)
        {
            Assert.Equal(0f, levels[i]);
        }
    }

    [Fact]
    public void LowFrequencyTonePeaksInBassBand()
    {
        var monitor = new AudioSpectrumMonitor(minIntervalMilliseconds: 0);
        var pcm = CreateStereoSineWave(150.0, SampleRate, SampleCount, amplitude: 0.7);

        monitor.AnalyzePcm16Stereo(pcm, SampleRate, bypassRateLimit: true);

        Span<float> levels = stackalloc float[AudioSpectrumMonitor.BandCount];
        monitor.CopyLevels(levels);

        Assert.True(levels[0] > 0.5f, $"Expected strong bass level, got {levels[0]}");
        Assert.True(levels[0] > levels[4] + 0.3f, $"Expected bass ({levels[0]}) >> treble ({levels[4]})");
    }

    [Fact]
    public void MidFrequencyTonePeaksInMidBand()
    {
        var monitor = new AudioSpectrumMonitor(minIntervalMilliseconds: 0);
        var pcm = CreateStereoSineWave(1_000.0, SampleRate, SampleCount, amplitude: 0.7);

        monitor.AnalyzePcm16Stereo(pcm, SampleRate, bypassRateLimit: true);

        Span<float> levels = stackalloc float[AudioSpectrumMonitor.BandCount];
        monitor.CopyLevels(levels);

        Assert.True(levels[2] > 0.5f, $"Expected strong mid level, got {levels[2]}");
        Assert.True(levels[2] > levels[0], $"Expected mid ({levels[2]}) > bass ({levels[0]})");
        Assert.True(levels[2] > levels[4], $"Expected mid ({levels[2]}) > treble ({levels[4]})");
    }

    [Fact]
    public void HighFrequencyTonePeaksInTrebleBand()
    {
        var monitor = new AudioSpectrumMonitor(minIntervalMilliseconds: 0);
        var pcm = CreateStereoSineWave(8_000.0, SampleRate, SampleCount, amplitude: 0.7);

        monitor.AnalyzePcm16Stereo(pcm, SampleRate, bypassRateLimit: true);

        Span<float> levels = stackalloc float[AudioSpectrumMonitor.BandCount];
        monitor.CopyLevels(levels);

        Assert.True(levels[4] > 0.4f, $"Expected strong treble level, got {levels[4]}");
        Assert.True(levels[4] > levels[0] + 0.3f, $"Expected treble ({levels[4]}) >> bass ({levels[0]})");
    }

    [Fact]
    public void ShortFrameIsZeroPaddedAndHandledSafely()
    {
        var monitor = new AudioSpectrumMonitor(minIntervalMilliseconds: 0);
        var shortPcm = CreateStereoSineWave(1_000.0, SampleRate, 128, amplitude: 0.7);

        monitor.AnalyzePcm16Stereo(shortPcm, SampleRate, bypassRateLimit: true);

        Span<float> levels = stackalloc float[AudioSpectrumMonitor.BandCount];
        monitor.CopyLevels(levels);

        Assert.True(levels[2] > 0.1f);
    }

    [Fact]
    public void StaleTimeoutAndResetClearLevelsToZero()
    {
        var monitor = new AudioSpectrumMonitor(minIntervalMilliseconds: 0);
        var pcm = CreateStereoSineWave(1_000.0, SampleRate, SampleCount, amplitude: 0.8);

        monitor.AnalyzePcm16Stereo(pcm, SampleRate, bypassRateLimit: true);

        Span<float> levels = stackalloc float[AudioSpectrumMonitor.BandCount];
        monitor.CopyLevels(levels, TimeSpan.Zero);
        for (var i = 0; i < levels.Length; i++)
        {
            Assert.Equal(0f, levels[i]);
        }

        monitor.CopyLevels(levels, TimeSpan.FromSeconds(5));
        Assert.True(levels[2] > 0.5f);

        monitor.Reset();
        monitor.CopyLevels(levels, TimeSpan.FromSeconds(5));
        for (var i = 0; i < levels.Length; i++)
        {
            Assert.Equal(0f, levels[i]);
        }
    }

    private static byte[] CreateStereoSineWave(
        double frequencyHz,
        int sampleRate,
        int sampleCount,
        double amplitude)
    {
        var bytes = new byte[sampleCount * 4];
        for (var i = 0; i < sampleCount; i++)
        {
            var sample = (short)Math.Round(
                Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate) * amplitude * short.MaxValue);
            var offset = i * 4;
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(offset, 2), sample);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(offset + 2, 2), sample);
        }
        return bytes;
    }
}
