using Zeno.Service.Games;

namespace Zeno.Service.Tests;

public class FrameStatsTests
{
    [Fact]
    public void ConstantFrameTimesGiveSameAverageAndLows()
    {
        var ft = Enumerable.Repeat(10.0, 1000).ToList(); // 100 FPS estáveis
        Assert.Equal(100, FrameStats.AverageFps(ft), 6);
        Assert.Equal(100, FrameStats.Fps1Low(ft), 6);
        Assert.Equal(100, FrameStats.Fps01Low(ft), 6);
        Assert.Equal(10, FrameStats.AverageFrameTime(ft), 6);
    }

    [Fact]
    public void OnePercentLowUsesP99FrameTime()
    {
        // 1000 quadros: 980 de 10 ms, 15 de 20 ms, 5 de 50 ms.
        var ft = Enumerable.Repeat(10.0, 980).Concat(Enumerable.Repeat(20.0, 15)).Concat(Enumerable.Repeat(50.0, 5)).ToList();
        // P99 por posto mais próximo = 990º menor valor = 20 ms → 50 FPS.
        Assert.Equal(50, FrameStats.Fps1Low(ft), 6);
        // P99,9 = 999º menor valor = 50 ms → 20 FPS.
        Assert.Equal(20, FrameStats.Fps01Low(ft), 6);
        // FPS médio = quadros / tempo total = 1000 / (9800 + 300 + 250) ms.
        Assert.Equal(1000 * 1000.0 / 10350.0, FrameStats.AverageFps(ft), 6);
    }

    [Fact]
    public void OrderDoesNotMatter()
    {
        var rnd = new Random(42);
        var ft = Enumerable.Range(0, 5000).Select(_ => 5 + rnd.NextDouble() * 20).ToList();
        var shuffled = ft.OrderBy(_ => rnd.Next()).ToList();
        Assert.Equal(FrameStats.Fps1Low(ft), FrameStats.Fps1Low(shuffled));
        Assert.Equal(FrameStats.Fps01Low(ft), FrameStats.Fps01Low(shuffled));
        Assert.True(FrameStats.Fps01Low(ft) <= FrameStats.Fps1Low(ft));
        Assert.True(FrameStats.Fps1Low(ft) <= FrameStats.AverageFps(ft));
    }

    [Fact]
    public void SmallSamplesUseWorstFrame()
    {
        var ft = new List<double> { 10, 12, 40 };
        Assert.Equal(25, FrameStats.Fps1Low(ft), 6);
        Assert.Equal(25, FrameStats.Fps01Low(ft), 6);
    }

    [Fact]
    public void EmptyInputReturnsZero()
    {
        var empty = new List<double>();
        Assert.Equal(0, FrameStats.AverageFps(empty));
        Assert.Equal(0, FrameStats.Fps1Low(empty));
        Assert.Equal(0, FrameStats.Fps01Low(empty));
        Assert.Equal(0, FrameStats.AverageFrameTime(empty));
    }
    [Fact]
    public void HistogramMatchesExactStatsAndCountsEveryFrameOfLongSessions()
    {
        var rnd = new Random(42);
        var exact = new List<double>();
        var h = new FrameTimeHistogram();
        // Sessão longa: 3 milhões de quadros (~2,8 h a 300 FPS); a primeira metade a 300 FPS, a segunda a 100 FPS.
        for (int i = 0; i < 3_000_000; i++)
        {
            double ft = (i < 1_500_000 ? 3.333 : 10.0) + rnd.NextDouble() * 2 + (i % 997 == 0 ? 300 : 0);
            exact.Add(ft);
            h.Add(ft);
        }
        Assert.Equal(3_000_000, h.Count);
        Assert.Equal(FrameStats.AverageFps(exact), h.AverageFps, 6);
        Assert.Equal(FrameStats.Fps1Low(exact), h.Fps1Low, 1);
        Assert.Equal(FrameStats.Fps01Low(exact), h.Fps01Low, 2);
    }

    [Fact]
    public void HistogramIgnoresInvalidFrameTimes()
    {
        var h = new FrameTimeHistogram();
        h.AddRange(new[] { 0, -1, double.NaN, double.PositiveInfinity, 10.0 });
        Assert.Equal(1, h.Count);
        Assert.Equal(100, h.AverageFps, 6);
        Assert.Equal(0, new FrameTimeHistogram().Fps1Low);
    }

    [Fact]
    public void TimelineIsDownsampledForStorage()
    {
        var pts = Enumerable.Range(0, 36_000).Select(i => new TimelinePoint(i, i % 2 == 0 ? 60 : 120, i % 3 == 0 ? null : 50, null)).ToList();
        var d = TimelineMath.Downsample(pts, 600);
        Assert.True(d.Count <= 600);
        Assert.Equal(0, d[0].T);
        Assert.Equal(90, d[0].Fps, 6);
        Assert.Equal(50, d[0].CpuLoad);
        Assert.Null(d[0].GpuLoad);
        Assert.Same(pts[0], TimelineMath.Downsample(pts.Take(10).ToList(), 600)[0]);
    }
}
