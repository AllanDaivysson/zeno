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
