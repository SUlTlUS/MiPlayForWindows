namespace DLNACast.Core.MiPlay;

/// <summary>
/// Thread-safe retention buffer matching HyperOS 2.0 mirror::audioSender::WritePacket
/// (libaudiomirror-jni.so @ 0x14be08..0x14beac): keeps recent encoded access units for
/// up to RetentionWindowUs (default 1,000,000 us = 1 s, constant 0xf4240) so late-joining
/// multi-room receivers can catch up via IsFirstWrite() replay.
/// </summary>
public sealed class MiPlayAudioHistoryBuffer
{
    public const long DefaultRetentionWindowUs = 1_000_000;

    private readonly Lock _gate = new();
    private readonly LinkedList<MiPlayEncodedAccessUnit> _units = new();
    private readonly long _retentionWindowUs;

    public MiPlayAudioHistoryBuffer(long retentionWindowUs = DefaultRetentionWindowUs)
    {
        if (retentionWindowUs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionWindowUs));
        }

        _retentionWindowUs = retentionWindowUs;
    }

    public long RetentionWindowUs => _retentionWindowUs;

    public int Count
    {
        get { lock (_gate) return _units.Count; }
    }

    public void Append(MiPlayEncodedAccessUnit unit)
    {
        lock (_gate)
        {
            _units.AddLast(unit);
            // Match audioSender::WritePacket: only prune when Count >= 2 and age >= retention window.
            while (_units.Count >= 2 && _units.First is { } oldest)
            {
                if (unit.PresentationTimeMicroseconds <= oldest.Value.PresentationTimeMicroseconds)
                {
                    break;
                }

                var ageUs = unit.PresentationTimeMicroseconds - oldest.Value.PresentationTimeMicroseconds;
                if (ageUs < (ulong)_retentionWindowUs)
                {
                    break;
                }

                _units.RemoveFirst();
            }
        }
    }

    public IReadOnlyList<MiPlayEncodedAccessUnit> SnapshotForLateJoiner(TimeSpan? maxBackfill = null)
    {
        lock (_gate)
        {
            if (_units.Count == 0)
            {
                return [];
            }

            if (maxBackfill is not { } limit)
            {
                return [.. _units];
            }

            var limitUs = (ulong)Math.Max(0, (long)Math.Round(limit.TotalMicroseconds));
            var latestPts = _units.Last!.Value.PresentationTimeMicroseconds;
            var result = new List<MiPlayEncodedAccessUnit>(_units.Count);
            foreach (var unit in _units)
            {
                if (latestPts >= unit.PresentationTimeMicroseconds &&
                    latestPts - unit.PresentationTimeMicroseconds <= limitUs)
                {
                    result.Add(unit);
                }
            }

            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _units.Clear();
        }
    }
}
