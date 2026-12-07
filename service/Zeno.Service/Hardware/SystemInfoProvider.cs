using System.Globalization;
using System.Management;
using Microsoft.Win32;

namespace Zeno.Service.Hardware;

/// <summary>Coleta informações estáticas do sistema via WMI/registro. O resultado é cacheado (exceto uptime).</summary>
public sealed class SystemInfoProvider
{
    private readonly object _lock = new();
    private Task<SystemInfo>? _cached;

    public Task<SystemInfo> GetAsync()
    {
        Task<SystemInfo> t;
        lock (_lock)
        {
            if (_cached == null || _cached.IsFaulted) _cached = Task.Run(Collect);
            t = _cached;
        }
        return WithUptime(t);
    }

    // await (e não ContinueWith + .Result) para propagar a exceção original em vez de AggregateException.
    private static async Task<SystemInfo> WithUptime(Task<SystemInfo> t) =>
        (await t.ConfigureAwait(false)) with { UptimeSec = Environment.TickCount64 / 1000 };

    /// <summary>Frequência configurada da RAM (MHz) — usada pelos sensores.</summary>
    public async Task<int?> RamClockMhzAsync()
    {
        var info = await GetAsync().ConfigureAwait(false);
        var speeds = info.Ram.Modules.Select(m => m.SpeedMhz).Where(s => s > 0).ToList();
        return speeds.Count > 0 ? speeds.Min() : null;
    }

    private static SystemInfo Collect()
    {
        var (os, build) = OsInfo();
        return new SystemInfo(
            os,
            build,
            Environment.MachineName,
            Environment.TickCount64 / 1000,
            Cpu(),
            Gpus(),
            Ram(),
            Motherboard(),
            Disks(),
            SafeGet(() => Native.ActivePowerPlanName(), null) ?? "Desconhecido");
    }

    internal static T SafeGet<T>(Func<T> f, T fallback)
    {
        try
        {
            return f();
        }
        catch (Exception ex)
        {
            Log.Warn("Coleta de informação falhou: " + ex.Message);
            return fallback;
        }
    }

    internal static IEnumerable<ManagementBaseObject> Query(string query, string scope = @"root\cimv2")
    {
        using var searcher = new ManagementObjectSearcher(scope, query);
        using var results = searcher.Get();
        // Materializa para poder descartar o searcher.
        return results.Cast<ManagementBaseObject>().ToList();
    }

    internal static string Str(ManagementBaseObject o, string prop)
    {
        try
        {
            return o[prop]?.ToString()?.Trim() ?? "";
        }
        catch (ManagementException)
        {
            return "";
        }
    }

    internal static long Long(ManagementBaseObject o, string prop)
    {
        try
        {
            var v = o[prop];
            return v == null ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is ManagementException or FormatException or InvalidCastException or OverflowException)
        {
            return 0;
        }
    }

    /// <summary>Converte data CIM (yyyymmddHHMMSS.mmmmmmsUUU) para ISO (somente data).</summary>
    internal static string? CimDate(string cim)
    {
        if (string.IsNullOrEmpty(cim) || cim.Length < 8) return null;
        if (DateTime.TryParseExact(cim[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return null;
    }

    private static (string Os, string Build) OsInfo()
    {
        string caption = "Windows";
        string build = Environment.OSVersion.Version.ToString();
        SafeGet(() =>
        {
            foreach (var o in Query("SELECT Caption, BuildNumber, Version FROM Win32_OperatingSystem"))
            {
                caption = Str(o, "Caption").Replace("Microsoft ", "");
                build = Str(o, "BuildNumber");
            }
            return 0;
        }, 0);
        // Acrescenta o UBR (revisão) e a versão de exibição (ex.: 24H2) do registro.
        SafeGet(() =>
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (k?.GetValue("UBR") is int ubr) build = $"{build}.{ubr}";
            if (k?.GetValue("DisplayVersion") is string dv && !string.IsNullOrWhiteSpace(dv)) caption = $"{caption} {dv}";
            return 0;
        }, 0);
        return (caption, build);
    }

    private static CpuInfo Cpu()
    {
        return SafeGet(() =>
        {
            var list = Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor").ToList();
            if (list.Count == 0) return new CpuInfo("Desconhecido", 0, Environment.ProcessorCount, 0);
            var name = Str(list[0], "Name");
            int cores = (int)list.Sum(o => Long(o, "NumberOfCores"));
            int threads = (int)list.Sum(o => Long(o, "NumberOfLogicalProcessors"));
            int mhz = (int)Long(list[0], "MaxClockSpeed");
            return new CpuInfo(name, cores, threads, mhz);
        }, new CpuInfo("Desconhecido", 0, Environment.ProcessorCount, 0));
    }

    public static string VendorOf(string name, string? compat = null)
    {
        var s = (name + " " + compat).ToLowerInvariant();
        if (s.Contains("nvidia") || s.Contains("geforce") || s.Contains("quadro")) return "nvidia";
        if (s.Contains("amd") || s.Contains("radeon") || s.Contains("advanced micro devices") || s.Contains("ati ")) return "amd";
        if (s.Contains("intel")) return "intel";
        return "other";
    }

    private static List<GpuInfo> Gpus()
    {
        return SafeGet(() =>
        {
            var vram = VramFromRegistry();
            var list = new List<GpuInfo>();
            foreach (var o in Query("SELECT Name, AdapterCompatibility, DriverVersion, DriverDate, AdapterRAM, PNPDeviceID FROM Win32_VideoController"))
            {
                var pnp = Str(o, "PNPDeviceID");
                // Adaptadores virtuais (ROOT\, SWD\) não são GPUs físicas.
                if (pnp.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) || pnp.StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase)) continue;
                var name = Str(o, "Name");
                long? vramMb = null;
                // DriverDesc nem sempre é idêntico ao nome do WMI (ex.: "Radeon RX 5500 XT" × "AMD Radeon RX 5500 XT").
                long bytes = vram.TryGetValue(name, out var exact) ? exact
                    : vram.Where(kv => name.Contains(kv.Key, StringComparison.OrdinalIgnoreCase) || kv.Key.Contains(name, StringComparison.OrdinalIgnoreCase))
                          .Select(kv => kv.Value).FirstOrDefault();
                if (bytes > 0) vramMb = bytes / (1024 * 1024);
                else
                {
                    // AdapterRAM é UInt32 e satura em 4 GB: só é confiável abaixo disso.
                    long ram = Long(o, "AdapterRAM");
                    if (ram > 0 && ram < 0xFFF00000L) vramMb = ram / (1024 * 1024);
                }
                list.Add(new GpuInfo(name, VendorOf(name, Str(o, "AdapterCompatibility")), vramMb, Str(o, "DriverVersion"), CimDate(Str(o, "DriverDate"))));
            }
            return list;
        }, new List<GpuInfo>());
    }

    /// <summary>VRAM real (64 bits) por nome do adaptador, da chave de classe de vídeo do registro.</summary>
    private static Dictionary<string, long> VramFromRegistry()
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (cls == null) return map;
        foreach (var sub in cls.GetSubKeyNames())
        {
            if (!sub.All(char.IsDigit)) continue;
            try
            {
                using var k = cls.OpenSubKey(sub);
                if (k?.GetValue("DriverDesc") is not string desc) continue;
                long bytes = k.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long l => l,
                    byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
                    _ => 0,
                };
                if (bytes == 0)
                {
                    bytes = k.GetValue("HardwareInformation.MemorySize") switch
                    {
                        int i => (uint)i,
                        byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0),
                        _ => 0,
                    };
                }
                if (bytes > 0) map[desc] = bytes;
            }
            catch (System.Security.SecurityException)
            {
                // Subchave protegida: ignora.
            }
        }
        return map;
    }

    private static RamInfo Ram()
    {
        var modules = SafeGet(() => Query("SELECT Capacity, ConfiguredClockSpeed, Speed, Manufacturer FROM Win32_PhysicalMemory")
            .Select(o =>
            {
                long cap = Long(o, "Capacity") / (1024 * 1024);
                int speed = (int)Long(o, "ConfiguredClockSpeed");
                if (speed <= 0) speed = (int)Long(o, "Speed");
                return new RamModule(cap, speed, Str(o, "Manufacturer"));
            }).ToList(), new List<RamModule>());
        long total = modules.Sum(m => m.CapacityMb);
        if (total <= 0) total = (long)(Native.MemoryStatus().ullTotalPhys / (1024 * 1024));
        return new RamInfo(total, modules);
    }

    private static MotherboardInfo Motherboard()
    {
        return SafeGet(() =>
        {
            string man = "", prod = "", bios = "";
            foreach (var o in Query("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
            {
                man = Str(o, "Manufacturer");
                prod = Str(o, "Product");
            }
            foreach (var o in Query("SELECT SMBIOSBIOSVersion FROM Win32_BIOS")) bios = Str(o, "SMBIOSBIOSVersion");
            return new MotherboardInfo(man, prod, bios);
        }, new MotherboardInfo("", "", ""));
    }

    private static List<DiskInfo> Disks()
    {
        // MSFT_PhysicalDisk informa tipo de mídia (SSD/HDD) e barramento (NVMe) sem exigir admin.
        var list = SafeGet(() => Query("SELECT FriendlyName, Size, MediaType, BusType FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage")
            .Select(o =>
            {
                long media = Long(o, "MediaType");
                long bus = Long(o, "BusType");
                string type = bus == 17 ? "NVMe" : media switch { 3 => "HDD", 4 => "SSD", _ => "Unknown" };
                return new DiskInfo(Str(o, "FriendlyName"), Math.Round(Long(o, "Size") / 1e9, 1), type);
            }).ToList(), new List<DiskInfo>());
        if (list.Count > 0) return list;
        return SafeGet(() => Query("SELECT Model, Size FROM Win32_DiskDrive")
            .Select(o => new DiskInfo(Str(o, "Model"), Math.Round(Long(o, "Size") / 1e9, 1), "Unknown")).ToList(), new List<DiskInfo>());
    }
}
