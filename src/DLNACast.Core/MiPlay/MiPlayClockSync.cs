namespace DLNACast.Core.MiPlay;

/// <summary>
/// Four-timestamp NTP-style exchange sample used by HyperOS 2.0
/// mirror::TimerAlgorithm (unitRound / unitOffset).
/// </summary>
public readonly record struct MiPlayTimerSample(
    long T1SendUs,
    long T2ServerReceiveUs,
    long T3ServerSendUs,
    long T4ClientReceiveUs)
{
    public long RoundTripUs => (T4ClientReceiveUs - T1SendUs) - (T3ServerSendUs - T2ServerReceiveUs);
    public double OffsetUs => ((T2ServerReceiveUs - T1SendUs) + (T3ServerSendUs - T4ClientReceiveUs)) / 2.0;
    public long MidpointUs => T1SendUs + ((T4ClientReceiveUs - T1SendUs) / 2);
}

/// <summary>
/// Sliding-window ordinary least squares linear regression, aligned with
/// HyperOS 2.0 mirror::LinearRegression (libaudiomirror-jni.so @ 0x1ce5e8).
/// </summary>
public sealed class MiPlayLinearRegression
{
    private readonly int _maxWindowSize;
    private readonly List<(double X, double Y)> _points = [];

    public MiPlayLinearRegression(int maxWindowSize = 32)
    {
        if (maxWindowSize < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWindowSize), "Window size must be at least 2.");
        }

        _maxWindowSize = maxWindowSize;
    }

    public int Count => _points.Count;

    public void AddPoint(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            return;
        }

        _points.Add((x, y));
        if (_points.Count > _maxWindowSize)
        {
            _points.RemoveAt(0);
        }
    }

    public void Clear() => _points.Clear();

    public bool TryApproximateLine(out double slope, out double intercept, out double rSquared)
    {
        slope = 0;
        intercept = 0;
        rSquared = 0;
        if (_points.Count < 2)
        {
            return false;
        }

        double sumX = 0, sumY = 0;
        foreach (var (x, y) in _points)
        {
            sumX += x;
            sumY += y;
        }

        var n = _points.Count;
        var meanX = sumX / n;
        var meanY = sumY / n;

        double sxx = 0, sxy = 0, syy = 0;
        foreach (var (x, y) in _points)
        {
            var dx = x - meanX;
            var dy = y - meanY;
            sxx += dx * dx;
            sxy += dx * dy;
            syy += dy * dy;
        }

        if (sxx <= 1e-12)
        {
            slope = 0;
            intercept = meanY;
            rSquared = syy <= 1e-12 ? 1.0 : 0.0;
            return true;
        }

        slope = sxy / sxx;
        intercept = meanY - (slope * meanX);

        if (syy <= 1e-12)
        {
            rSquared = 1.0;
        }
        else
        {
            var r = sxy / Math.Sqrt(sxx * syy);
            rSquared = Math.Clamp(r * r, 0.0, 1.0);
        }

        return true;
    }
}

/// <summary>
/// Multi-speaker clock drift and offset estimator aligned with HyperOS 2.0
/// mirror::ClockSync and mirror::TimerAlgorithm (libaudiomirror-jni.so).
/// Keeps lowest-RTT samples and fits linear drift (ppm) to project synced time.
/// </summary>
public sealed class MiPlayClockSync
{
    private readonly Lock _gate = new();
    private readonly MiPlayLinearRegression _regression;
    private readonly List<MiPlayTimerSample> _burstBuffer = [];
    private readonly int _burstSize;
    private long _anchorLocalUs;
    private bool _hasAnchor;
    private double _slope;
    private double _interceptUs;
    private long _manualOffsetUs;
    private long _bestRoundTripUs = long.MaxValue;
    private int _acceptedSampleCount;

    public MiPlayClockSync(int regressionWindowSize = 32, int burstSize = 5)
    {
        if (burstSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(burstSize));
        }

        _regression = new MiPlayLinearRegression(regressionWindowSize);
        _burstSize = burstSize;
    }

    public double CurrentDriftPpm
    {
        get { lock (_gate) return _slope * 1_000_000.0; }
    }

    public double EstimatedOffsetUs
    {
        get { lock (_gate) return _interceptUs + _manualOffsetUs; }
    }

    public long BestRoundTripUs
    {
        get { lock (_gate) return _bestRoundTripUs == long.MaxValue ? 0 : _bestRoundTripUs; }
    }

    public int AcceptedSampleCount
    {
        get { lock (_gate) return _acceptedSampleCount; }
    }

    public void AddSample(MiPlayTimerSample sample)
    {
        if (sample.RoundTripUs < 0)
        {
            return;
        }

        lock (_gate)
        {
            _burstBuffer.Add(sample);
            if (_burstBuffer.Count < _burstSize)
            {
                return;
            }

            // TimerAlgorithm::makeBestData style: choose the lowest-RTT sample in each burst.
            var best = _burstBuffer[0];
            for (var i = 1; i < _burstBuffer.Count; i++)
            {
                if (_burstBuffer[i].RoundTripUs < best.RoundTripUs)
                {
                    best = _burstBuffer[i];
                }
            }
            _burstBuffer.Clear();
            AcceptBestSampleLocked(best);
        }
    }

    public void FlushBurst()
    {
        lock (_gate)
        {
            if (_burstBuffer.Count == 0)
            {
                return;
            }

            var best = _burstBuffer[0];
            for (var i = 1; i < _burstBuffer.Count; i++)
            {
                if (_burstBuffer[i].RoundTripUs < best.RoundTripUs)
                {
                    best = _burstBuffer[i];
                }
            }
            _burstBuffer.Clear();
            AcceptBestSampleLocked(best);
        }
    }

    public void ApplyManualOffsetUs(long offsetUs)
    {
        lock (_gate)
        {
            _manualOffsetUs += offsetUs;
        }
    }

    public void SetManualOffsetUs(long offsetUs)
    {
        lock (_gate)
        {
            _manualOffsetUs = offsetUs;
        }
    }

    public long CalculateSyncedTimeUs(long localTimeUs)
    {
        lock (_gate)
        {
            if (!_hasAnchor)
            {
                return localTimeUs + _manualOffsetUs;
            }

            var x = localTimeUs - _anchorLocalUs;
            var offset = _interceptUs + (_slope * x);
            return localTimeUs + (long)Math.Round(offset) + _manualOffsetUs;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _regression.Clear();
            _burstBuffer.Clear();
            _hasAnchor = false;
            _anchorLocalUs = 0;
            _slope = 0;
            _interceptUs = 0;
            _manualOffsetUs = 0;
            _bestRoundTripUs = long.MaxValue;
            _acceptedSampleCount = 0;
        }
    }

    private void AcceptBestSampleLocked(MiPlayTimerSample best)
    {
        if (!_hasAnchor)
        {
            _anchorLocalUs = best.MidpointUs;
            _hasAnchor = true;
            _interceptUs = best.OffsetUs;
        }

        if (best.RoundTripUs < _bestRoundTripUs)
        {
            _bestRoundTripUs = best.RoundTripUs;
        }

        var x = (double)(best.MidpointUs - _anchorLocalUs);
        _regression.AddPoint(x, best.OffsetUs);
        _acceptedSampleCount++;

        if (_regression.TryApproximateLine(out var slope, out var intercept, out _))
        {
            _slope = slope;
            _interceptUs = intercept;
        }
    }
}
