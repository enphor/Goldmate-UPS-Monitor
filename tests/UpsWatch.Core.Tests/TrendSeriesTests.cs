using UpsWatch.Core;

namespace UpsWatch.Core.Tests;

public class TrendSeriesTests
{
    [Fact]
    public void Add_RejectsTooCloseOutOfOrderAndNonFinite()
    {
        var s = new TrendSeries(100, 500);
        Assert.True(s.Add(1000, 120, false));
        Assert.False(s.Add(1200, 120, false));          // < 500 ms after last
        Assert.False(s.Add(900, 120, false));           // goes backwards
        Assert.False(s.Add(2000, double.NaN, false));
        Assert.False(s.Add(2000, double.PositiveInfinity, false));
        Assert.True(s.Add(1500, 121, true));            // exactly the min gap
        Assert.Equal(2, s.Count);
        Assert.Equal(121, s.Last!.Value.Value);
        Assert.True(s.Last!.Value.OnBattery);
    }

    [Fact]
    public void Capacity_DropsOldest()
    {
        var s = new TrendSeries(5, 1);
        for (int i = 0; i < 12; i++) s.Add(i * 1000, i, false);
        Assert.Equal(5, s.Count);
        var w = s.Window(100_000, 1_000_000);
        Assert.Equal(7, w[0].Value);                    // 0..6 were dropped
        Assert.Equal(11, w[^1].Value);
    }

    [Fact]
    public void Window_IsInclusiveAtLowerBoundAndOrdered()
    {
        var s = new TrendSeries(100, 1);
        for (int i = 0; i <= 10; i++) s.Add(i * 1000, i, false);   // t = 0..10000
        var w = s.Window(10_000, 3_000);                            // from = 7000
        Assert.Equal(new double[] { 7, 8, 9, 10 }, w.Select(x => x.Value).ToArray());
        Assert.Empty(s.Window(50_000, 1_000));                      // nothing recent
        Assert.Equal(11, s.Window(10_000, 1_000_000).Count);        // span larger than data
    }

    [Fact]
    public void Stats_MinMaxAvg_AndEmpty()
    {
        Assert.Null(TrendSeries.Stats(new List<TrendSample>()));
        var s = new TrendSeries(100, 1);
        s.Add(0, 119.0, true); s.Add(1000, 121.0, false); s.Add(2000, 120.0, false);
        var st = TrendSeries.Stats(s.Window(2000, 10_000))!.Value;
        Assert.Equal(119.0, st.Min);
        Assert.Equal(121.0, st.Max);
        Assert.Equal(120.0, st.Avg, 6);
        Assert.Equal(3, st.Count);
    }
}
