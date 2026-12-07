using System.Text.Json.Serialization;

namespace Zeno.Service;

// Tipos do contrato (SPEC.md). Serializados em camelCase. Campos "number|null" são sempre emitidos
// (com null quando não há dado); campos opcionais ("?") são omitidos quando nulos.

public sealed record SystemInfo(
    string Os,
    string OsBuild,
    string Hostname,
    long UptimeSec,
    CpuInfo Cpu,
    IReadOnlyList<GpuInfo> Gpus,
    RamInfo Ram,
    MotherboardInfo Motherboard,
    IReadOnlyList<DiskInfo> Disks,
    string PowerPlan);

public sealed record CpuInfo(string Name, int Cores, int Threads, int BaseClockMhz);

public sealed record GpuInfo(string Name, string Vendor, long? VramMb, string DriverVersion, string? DriverDate);

public sealed record RamInfo(long TotalMb, IReadOnlyList<RamModule> Modules);

public sealed record RamModule(long CapacityMb, int SpeedMhz, string Manufacturer);

public sealed record MotherboardInfo(string Manufacturer, string Product, string BiosVersion);

public sealed record DiskInfo(string Model, double SizeGb, string Type);

public sealed record SensorFrame(
    string T,
    CpuSensors Cpu,
    GpuSensors? Gpu,
    RamSensors Ram,
    IReadOnlyList<DiskSensors> Disks,
    NetSensors Net,
    bool SensorsAvailable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SensorsHint);

public sealed record CpuSensors(double? LoadPct, double? TempC, double? ClockMhz, double? PowerW, IReadOnlyList<double> PerCoreLoad);

public sealed record GpuSensors(
    string Name,
    double? LoadPct,
    double? TempC,
    double? HotspotC,
    double? CoreClockMhz,
    double? MemClockMhz,
    double? VramUsedMb,
    double? VramTotalMb,
    double? PowerW,
    double? FanRpm);

public sealed record RamSensors(double UsedMb, double TotalMb, double LoadPct, double? ClockMhz);

public sealed record DiskSensors(string Name, double? UsedPct, double? TempC, double? ActivityPct);

public sealed record NetSensors(double DownKbps, double UpKbps);

public sealed record HistoryPoint(string T, double V);

public sealed record GameFrame(
    string Process,
    int Pid,
    double Fps,
    double FrameTimeMs,
    double Fps1Low,
    double Fps01Low,
    double? CpuLoadPct,
    double? CpuTempC,
    double? CpuClockMhz,
    double? GpuLoadPct,
    double? GpuTempC,
    double? GpuCoreClockMhz,
    double? GpuMemClockMhz,
    double? VramUsedMb,
    double? RamUsedMb,
    double? RamClockMhz);

public sealed record GameSession(
    string Id,
    string Process,
    string StartedAt,
    string EndedAt,
    double DurationSec,
    double AvgFps,
    double Fps1Low,
    double Fps01Low,
    double? MaxCpuTempC,
    double? MaxGpuTempC,
    IReadOnlyList<TimelinePoint> Timeline);

public sealed record TimelinePoint(double T, double Fps, double? CpuLoad, double? GpuLoad);

public sealed class CrashEvent
{
    public required string Id { get; init; }
    public required string Time { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; set; }
    public required string Severity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Module { get; set; }

    public required string Source { get; set; }
    public required string Summary { get; set; }
    public required IReadOnlyList<string> Causes { get; set; }
    public required IReadOnlyList<string> Solutions { get; set; }
    public required string Raw { get; set; }

    [JsonIgnore]
    public DateTime TimeUtc { get; init; }

    /// <summary>
    /// Registros que compõem o evento ("sys-&lt;RecordId&gt;", "app-&lt;RecordId&gt;", "dmp-&lt;arquivo&gt;"). O Id de um evento
    /// agrupado muda quando chega um registro novo (ex.: o 1001 do WER grava minutos depois do 41/6008), então
    /// deduplicação de notificações e busca por id usam estas chaves.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> RecordKeys { get; init; } = Array.Empty<string>();
}

public sealed record DriverDevice(
    string Category,
    string DeviceName,
    string Manufacturer,
    string HardwareId,
    string InstalledVersion,
    string? InstalledDate,
    string Status,
    IReadOnlyList<DriverUpdate> Updates,
    string Notes);

public sealed record DriverUpdate(string UpdateId, string Title, string? Version, string Source, double? SizeMb, bool Recommended);

public sealed record DriverInstallResult(string UpdateId, bool Ok, bool RebootRequired, string Message);

public sealed record DriversProgress(string Stage, double Percent, string Message);

public sealed record AlertEvent(string Kind, double Value, double Limit);

public static class Num
{
    /// <summary>Arredonda e converte NaN/Infinito em null (JSON não aceita NaN).</summary>
    public static double? R(double? v, int digits = 1)
    {
        if (v is not { } d || double.IsNaN(d) || double.IsInfinity(d)) return null;
        return Math.Round(d, digits);
    }

    public static double? R(float? v, int digits = 1) => R(v.HasValue ? (double)v.Value : null, digits);

    public static double R0(double v, int digits = 1) =>
        double.IsNaN(v) || double.IsInfinity(v) ? 0 : Math.Round(v, digits);
}

public static class Iso
{
    public static string Utc(DateTime t) =>
        (t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    public static string Now() => Utc(DateTime.UtcNow);
}
