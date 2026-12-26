using System.Buffers.Binary;
using System.Diagnostics;

namespace DLNACast.Core.Audio;

/// <summary>
/// Thread-safe, zero-allocation 5-band FFT audio spectrum analyzer driven by live
/// stereo signed-16 PCM frames.
/// </summary>
public sealed class AudioSpectrumMonitor
{
    public const int BandCount = 5;
    private const int FftSize = 512;
    private const int FftBits = 9; // log2(512)
    private const double MinDecibels = -56.0;
    private const double MaxDecibels = -6.0;
    private const double DecibelRange = MaxDecibels - MinDecibels;
    private static readonly TimeSpan DefaultStaleTimeout = TimeSpan.FromMilliseconds(180);

    private static readonly (double MinHz, double MaxHz)[] FrequencyBands =
    [
        (60.0, 250.0),      // Bass
        (250.0, 600.0),     // Low-mid
        (600.0, 1_600.0),   // Mid
        (1_600.0, 4_500.0), // Upper-mid
        (4_500.0, 14_000.0),// Treble
    ];

    private static readonly double[] HannWindow = CreateHannWindow();
    private static readonly int[] BitReverse = CreateBitReverseTable();

    public static AudioSpectrumMonitor Default { get; } = new();

    private readonly Lock _gate = new();
    private readonly long _minIntervalTicks;
    private readonly double[] _real = new double[FftSize];
    private readonly double[] _imag = new double[FftSize];
    private readonly float[] _levels = new float[BandCount];
    private long _lastAnalyzedTimestamp;

    public AudioSpectrumMonitor(int minIntervalMilliseconds = 25)
    {
        if (minIntervalMilliseconds < 0) throw new ArgumentOutOfRangeException(nameof(minIntervalMilliseconds));
        _minIntervalTicks = minIntervalMilliseconds == 0
            ? 0
            : (long)(Stopwatch.Frequency * (minIntervalMilliseconds / 1_000.0));
    }

    public void AnalyzePcm16Stereo(
        ReadOnlySpan<byte> pcm16Stereo,
        int sampleRate,
        bool bypassRateLimit = false)
    {
        const int bytesPerStereoSample = 4;
        if (sampleRate <= 0 || pcm16Stereo.Length < bytesPerStereoSample) return;

        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (!bypassRateLimit &&
                _minIntervalTicks > 0 &&
                _lastAnalyzedTimestamp != 0 &&
                now - _lastAnalyzedTimestamp < _minIntervalTicks)
            {
                return;
            }

            var totalSamples = pcm16Stereo.Length / bytesPerStereoSample;
            var startSample = totalSamples > FftSize ? totalSamples - FftSize : 0;
            var count = Math.Min(FftSize, totalSamples);

            for (var i = 0; i < count; i++)
            {
                var offset = (startSample + i) * bytesPerStereoSample;
                var left = BinaryPrimitives.ReadInt16LittleEndian(pcm16Stereo.Slice(offset, 2));
                var right = BinaryPrimitives.ReadInt16LittleEndian(pcm16Stereo.Slice(offset + 2, 2));
                var mono = (left + right) * (0.5 / 32768.0);
                _real[i] = mono * HannWindow[i];
                _imag[i] = 0.0;
            }

            for (var i = count; i < FftSize; i++)
            {
                _real[i] = 0.0;
                _imag[i] = 0.0;
            }

            ComputeFftInPlace(_real, _imag);

            var binWidthHz = sampleRate / (double)FftSize;
            const int maxBin = FftSize / 2;
            const double magnitudeScale = 4.0 / FftSize; // Compensates for Hann window coherent gain (0.5) * 2 (one-sided spectrum)

            for (var band = 0; band < BandCount; band++)
            {
                var (minHz, maxHz) = FrequencyBands[band];
                var startBin = Math.Clamp((int)Math.Floor(minHz / binWidthHz), 1, maxBin);
                var endBin = Math.Clamp((int)Math.Ceiling(maxHz / binWidthHz), startBin, maxBin);

                var sumSquares = 0.0;
                var binCount = 0;
                for (var bin = startBin; bin <= endBin; bin++)
                {
                    var re = _real[bin];
                    var im = _imag[bin];
                    var mag = Math.Sqrt(re * re + im * im) * magnitudeScale;
                    sumSquares += mag * mag;
                    binCount++;
                }

                var rms = binCount > 0 ? Math.Sqrt(sumSquares / binCount) : 0.0;
                if (rms <= 1e-6)
                {
                    _levels[band] = 0f;
                }
                else
                {
                    var db = 20.0 * Math.Log10(rms);
                    var normalized = (db - MinDecibels) / DecibelRange;
                    _levels[band] = (float)Math.Clamp(normalized, 0.0, 1.0);
                }
            }

            _lastAnalyzedTimestamp = now;
        }
    }

    public void CopyLevels(Span<float> destination, TimeSpan? staleTimeout = null)
    {
        var count = Math.Min(destination.Length, BandCount);
        if (count <= 0) return;

        var timeout = staleTimeout ?? DefaultStaleTimeout;
        var timeoutTicks = timeout <= TimeSpan.Zero
            ? 0L
            : (long)(Stopwatch.Frequency * timeout.TotalSeconds);
        var now = Stopwatch.GetTimestamp();

        lock (_gate)
        {
            if (_lastAnalyzedTimestamp == 0 ||
                (timeoutTicks == 0L || now - _lastAnalyzedTimestamp > timeoutTicks))
            {
                destination[..count].Clear();
                return;
            }

            _levels.AsSpan(0, count).CopyTo(destination);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_levels);
            _lastAnalyzedTimestamp = 0;
        }
    }

    private static void ComputeFftInPlace(double[] real, double[] imag)
    {
        for (var i = 0; i < FftSize; i++)
        {
            var j = BitReverse[i];
            if (j > i)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (var size = 2; size <= FftSize; size <<= 1)
        {
            var halfSize = size >> 1;
            var angleStep = -2.0 * Math.PI / size;
            var wStepRe = Math.Cos(angleStep);
            var wStepIm = Math.Sin(angleStep);

            for (var start = 0; start < FftSize; start += size)
            {
                var wRe = 1.0;
                var wIm = 0.0;
                for (var k = 0; k < halfSize; k++)
                {
                    var even = start + k;
                    var odd = even + halfSize;

                    var tRe = wRe * real[odd] - wIm * imag[odd];
                    var tIm = wRe * imag[odd] + wIm * real[odd];

                    real[odd] = real[even] - tRe;
                    imag[odd] = imag[even] - tIm;
                    real[even] += tRe;
                    imag[even] += tIm;

                    var nextWRe = wRe * wStepRe - wIm * wStepIm;
                    wIm = wRe * wStepIm + wIm * wStepRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    private static double[] CreateHannWindow()
    {
        var window = new double[FftSize];
        for (var i = 0; i < FftSize; i++)
        {
            window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));
        }
        return window;
    }

    private static int[] CreateBitReverseTable()
    {
        var table = new int[FftSize];
        for (var i = 0; i < FftSize; i++)
        {
            var value = i;
            var reversed = 0;
            for (var b = 0; b < FftBits; b++)
            {
                reversed = (reversed << 1) | (value & 1);
                value >>= 1;
            }
            table[i] = reversed;
        }
        return table;
    }
}
