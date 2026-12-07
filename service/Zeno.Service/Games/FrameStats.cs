namespace Zeno.Service.Games;

/// <summary>Cálculos de FPS a partir de tempos de quadro (ms).</summary>
public static class FrameStats
{
    /// <summary>FPS médio = quadros / tempo total (não a média dos FPS instantâneos).</summary>
    public static double AverageFps(IReadOnlyCollection<double> frameTimesMs)
    {
        if (frameTimesMs.Count == 0) return 0;
        double total = frameTimesMs.Sum();
        return total <= 0 ? 0 : frameTimesMs.Count * 1000.0 / total;
    }

    public static double AverageFrameTime(IReadOnlyCollection<double> frameTimesMs) =>
        frameTimesMs.Count == 0 ? 0 : frameTimesMs.Average();

    /// <summary>
    /// "X% low" pelo método de percentil: FPS equivalente ao tempo de quadro no percentil (100 − X).
    /// Ex.: 1% low = 1000 / P99(frametime); 0,1% low = 1000 / P99,9(frametime). Percentil por posto mais próximo.
    /// </summary>
    public static double PercentLowFps(IReadOnlyCollection<double> frameTimesMs, double lowPercent)
    {
        if (frameTimesMs.Count == 0) return 0;
        var sorted = frameTimesMs.ToArray();
        Array.Sort(sorted);
        double p = 1 - lowPercent / 100.0;
        int rank = (int)Math.Ceiling(p * sorted.Length);
        int idx = Math.Clamp(rank - 1, 0, sorted.Length - 1);
        double ft = sorted[idx];
        return ft <= 0 ? 0 : 1000.0 / ft;
    }

    public static double Fps1Low(IReadOnlyCollection<double> frameTimesMs) => PercentLowFps(frameTimesMs, 1);

    public static double Fps01Low(IReadOnlyCollection<double> frameTimesMs) => PercentLowFps(frameTimesMs, 0.1);
}

/// <summary>
/// Acumula tempos de quadro de uma sessão inteira em memória constante: baldes de 0,01 ms até 250 ms (quadros mais
/// lentos guardados exatos). Média exata (soma/contagem); 1%/0,1% low pelo mesmo método de percentil de
/// <see cref="FrameStats.PercentLowFps"/>, com erro ≤ 0,005 ms no tempo de quadro.
/// </summary>
public sealed class FrameTimeHistogram
{
    private const double Resolution = 0.01;
    private const int Bins = 25_000;
    private const int MaxSlow = 200_000;

    private readonly int[] _bins = new int[Bins];
    private readonly List<double> _slow = new();
    private int _slowOverflow;

    public long Count { get; private set; }
    public double TotalMs { get; private set; }

    public void Add(double frameTimeMs)
    {
        if (!(frameTimeMs > 0) || double.IsInfinity(frameTimeMs)) return;
        Count++;
        TotalMs += frameTimeMs;
        int b = (int)(frameTimeMs / Resolution);
        if (b < Bins) _bins[b]++;
        else if (_slow.Count < MaxSlow) _slow.Add(frameTimeMs);
        else _slowOverflow++;
    }

    public void AddRange(IEnumerable<double> frameTimesMs)
    {
        foreach (var f in frameTimesMs) Add(f);
    }

    public double AverageFps => Count == 0 || TotalMs <= 0 ? 0 : Count * 1000.0 / TotalMs;

    public double PercentLowFps(double lowPercent)
    {
        if (Count == 0) return 0;
        double p = 1 - lowPercent / 100.0;
        long rank = Math.Clamp((long)Math.Ceiling(p * Count), 1, Count);
        long acc = 0;
        for (int b = 0; b < Bins; b++)
        {
            acc += _bins[b];
            if (acc >= rank) return 1000.0 / ((b + 0.5) * Resolution);
        }
        // Está entre os quadros lentos (> 250 ms).
        var slow = _slow.ToArray();
        Array.Sort(slow);
        long idx = rank - acc - 1;
        double ft = idx < slow.Length ? slow[idx] : (slow.Length > 0 ? slow[^1] : Bins * Resolution);
        return 1000.0 / ft;
    }

    public double Fps1Low => PercentLowFps(1);

    public double Fps01Low => PercentLowFps(0.1);
}

public static class TimelineMath
{
    /// <summary>Reduz a linha do tempo a no máximo <paramref name="maxPoints"/> pontos (média por balde).</summary>
    public static List<TimelinePoint> Downsample(IReadOnlyList<TimelinePoint> points, int maxPoints)
    {
        if (points.Count <= maxPoints || maxPoints <= 0) return points.ToList();
        int size = (int)Math.Ceiling(points.Count / (double)maxPoints);
        var result = new List<TimelinePoint>(maxPoints);
        for (int i = 0; i < points.Count; i += size)
        {
            var chunk = points.Skip(i).Take(size).ToList();
            static double? Avg(IEnumerable<double?> v)
            {
                var l = v.Where(x => x.HasValue).Select(x => x!.Value).ToList();
                return l.Count == 0 ? null : Math.Round(l.Average(), 1);
            }
            result.Add(new TimelinePoint(
                Math.Round(chunk[0].T),
                Math.Round(chunk.Average(c => c.Fps), 1),
                Avg(chunk.Select(c => c.CpuLoad)),
                Avg(chunk.Select(c => c.GpuLoad))));
        }
        return result;
    }
}
