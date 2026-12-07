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
}
