using System.Globalization;

namespace Zeno.Service.Games;

/// <summary>Uma linha (um Present) da saída CSV do PresentMon.</summary>
public readonly record struct PresentRow(string Application, int ProcessId, double MsBetweenPresents, double? MsBetweenDisplayChange, double TimeMs);

/// <summary>
/// Parser da saída CSV do PresentMon 2.x (verificado com PresentMon 2.6.1, métricas v2 padrão):
/// Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,
/// TimeInMs,MsBetweenSimulationStart,MsBetweenPresents,MsBetweenDisplayChange,...,CPUStartTimeInMs,...
/// Também aceita o formato v1 (--v1_metrics: TimeInSeconds). Valores ausentes aparecem como "NA".
/// </summary>
public sealed class PresentMonCsv
{
    private int _app = -1, _pid = -1, _between = -1, _display = -1, _cpuStartMs = -1, _timeMs = -1, _timeSec = -1;
    private int _columns;

    public bool HasHeader { get; private set; }

    public bool TryParseHeader(string line)
    {
        var cols = line.TrimStart('﻿').Trim().Split(',');
        int Find(string name) => Array.FindIndex(cols, c => string.Equals(c.Trim(), name, StringComparison.OrdinalIgnoreCase));
        _app = Find("Application");
        _pid = Find("ProcessID");
        _between = Find("MsBetweenPresents");
        _display = Find("MsBetweenDisplayChange");
        _cpuStartMs = Find("CPUStartTimeInMs");
        _timeMs = Find("TimeInMs");
        _timeSec = Find("TimeInSeconds");
        _columns = cols.Length;
        HasHeader = _app >= 0 && _pid >= 0 && _between >= 0 && (_cpuStartMs >= 0 || _timeMs >= 0 || _timeSec >= 0);
        return HasHeader;
    }

    public PresentRow? ParseRow(string line)
    {
        if (!HasHeader || string.IsNullOrWhiteSpace(line)) return null;
        var cols = line.Split(',');
        if (cols.Length < _columns) return null;
        if (cols.Length > _columns)
        {
            // O PresentMon não usa aspas: um nome de processo com vírgula ("Jogo, O.exe") desloca as colunas.
            // Application é o único campo de texto livre: junta o excedente nele.
            int extra = cols.Length - _columns;
            var merged = new List<string>(_columns);
            merged.AddRange(cols[.._app]);
            merged.Add(string.Join(",", cols[_app..(_app + extra + 1)]));
            merged.AddRange(cols[(_app + extra + 1)..]);
            cols = merged.ToArray();
        }
        if (!int.TryParse(cols[_pid], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) return null;
        if (!TryNum(cols[_between], out var between) || between <= 0) return null;
        double? display = _display >= 0 && TryNum(cols[_display], out var d) ? d : null;

        double time;
        if (_cpuStartMs >= 0 && TryNum(cols[_cpuStartMs], out var cs)) time = cs;
        else if (_timeMs >= 0 && TryNum(cols[_timeMs], out var tm)) time = tm;
        else if (_timeSec >= 0 && TryNum(cols[_timeSec], out var ts)) time = ts * 1000;
        else return null;

        return new PresentRow(cols[_app].Trim(), pid, between, display, time);
    }

    private static bool TryNum(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !double.IsNaN(v);
}
