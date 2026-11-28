namespace UpsWatch.Core;

/// <summary>One plotted point: monotonic-clock milliseconds, value, and whether the UPS was on battery.</summary>
public readonly record struct TrendSample(long TMs, double Value, bool OnBattery);

/// <summary>Min/max/average over a window of samples.</summary>
public readonly record struct TrendStats(double Min, double Max, double Avg, int Count);

/// <summary>
/// Bounded in-memory time series for the monitor's trend graph (UI thread only).
/// Samples closer together than <c>minGapMs</c> (or out of order) are rejected so a
/// double refresh can't create a zero-width spike; the oldest samples are dropped
/// once <c>capacity</c> is exceeded (default 7200 = 2 h at 1 Hz).
/// </summary>
public sealed class TrendSeries
{
    private readonly List<TrendSample> _s = new();
    private readonly int _cap;
    private readonly long _minGapMs;

    public TrendSeries(int capacity = 7200, long minGapMs = 500)
    {
        if (capacity < 2) throw new ArgumentOutOfRangeException(nameof(capacity));
        _cap = capacity;
        _minGapMs = minGapMs;
    }

    public int Count => _s.Count;

    public TrendSample? Last => _s.Count > 0 ? _s[^1] : null;

    /// <returns>true when the sample was stored.</returns>
    public bool Add(long tMs, double value, bool onBattery)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return false;
        if (_s.Count > 0 && tMs - _s[^1].TMs < _minGapMs) return false;
        _s.Add(new TrendSample(tMs, value, onBattery));
        if (_s.Count > _cap) _s.RemoveRange(0, _s.Count - _cap);
        return true;
    }

    /// <summary>Samples with TMs &gt;= nowMs - spanMs, oldest first (a copy).</summary>
    public List<TrendSample> Window(long nowMs, long spanMs)
    {
        long from = nowMs - spanMs;
        int lo = 0, hi = _s.Count;              // first index with TMs >= from
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_s[mid].TMs < from) lo = mid + 1; else hi = mid;
        }
        return _s.GetRange(lo, _s.Count - lo);
    }

    public static TrendStats? Stats(IReadOnlyList<TrendSample> w)
    {
        if (w.Count == 0) return null;
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        foreach (var s in w)
        {
            if (s.Value < min) min = s.Value;
            if (s.Value > max) max = s.Value;
            sum += s.Value;
        }
        return new TrendStats(min, max, sum / w.Count, w.Count);
    }
}
