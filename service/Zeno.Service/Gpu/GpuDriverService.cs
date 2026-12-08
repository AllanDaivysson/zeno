using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Management;
using Microsoft.Win32;
using Zeno.Service.Data;
using Zeno.Service.Protocol;
using Zeno.Service.SystemOps;
using Zeno.Service.Util;

namespace Zeno.Service.Gpu;

public sealed record GpuDriverVersion(string Id, string Version, string? WddmVersion, string? ReleaseDate, string Source, bool Installable, string? Url, string Notes);

public sealed record GpuIdentity(string Name, string Vendor, string InstalledVersion);

public sealed record GpuVersions(GpuIdentity Gpu, IReadOnlyList<GpuDriverVersion> Versions, string? VendorError);

public sealed record GpuInstallResult(bool Ok, bool RebootRequired, string Message);

/// <param name="Pending">Há uma limpeza agendada que ainda não rodou (pode ser cancelada).</param>
public sealed record DduStatus(bool Downloaded, string? Version, string? Path, bool Pending = false);

public sealed record DduCancelResult(bool Ok, string Message);

/// <summary>Dispositivo de vídeo e os pacotes de driver que servem nele (pnputil /enum-devices /drivers /format xml).</summary>
public sealed record DisplayDevice(string InstanceId, string Name, string Vendor, string? InstalledInf, IReadOnlyList<LocalDriver> Drivers);

public sealed record LocalDriver(string Inf, string? OriginalName, string Provider, string Version, DateTime? Date, string MatchingDeviceId, string Status);

/// <summary>
/// Drivers de vídeo: versões disponíveis (DriverStore + fabricante), troca de versão e remoção limpa com DDU.
/// Toda alteração passa pelo <see cref="ActionLog"/>.
/// </summary>
public sealed partial class GpuDriverService
{
    private const string NvLookupUrl = "https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=3";
    private const string NvDriverUrl = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php?func=DriverManualLookup&psid={0}&pfid={1}&osID=57&languageCode=1033&isWHQL=1&dch=1&sort1=0&numberOfResults=12";
    public const string AmdDriversPage = "https://www.amd.com/pt/support/download/drivers.html";
    public const string IntelArcPage = "https://www.intel.com/content/www/us/en/download/785597/intel-arc-iris-xe-graphics-windows.html";
    private const string DduListUrl = "https://www.wagnardsoft.com/display-driver-uninstaller-DDU-";
    private const string WuPolicyPath = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string WuPolicyName = "ExcludeWUDriversInQualityUpdate";

    private readonly IMessageSink _sink;
    private readonly ActionLog _actions;
    private readonly string _dataDir;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private List<GpuDriverVersion> _lastVersions = new();

    public GpuDriverService(IMessageSink sink, ActionLog actions, string dataDir)
    {
        _sink = sink;
        _actions = actions;
        _dataDir = dataDir;
        _actions.RegisterUndo("gpu.installVersion", UndoInstallAsync);
    }

    private string ToolsDir => Path.Combine(_dataDir, "tools");
    /// <summary>Cópia antiga do DDU (pasta do usuário, sem proteção). Só é usada para mostrar status; nunca executada elevada.</summary>
    private string LegacyDduDir => Path.Combine(ToolsDir, "DDU");
    /// <summary>DDU extraído direto do pacote assinado numa pasta que só administradores alteram.</summary>
    private static string SecureDduDir => SecureDir.PathOf("ddu-tool");
    private string DduDir => Directory.Exists(SecureDduDir) || Native.IsAdministrator() ? SecureDduDir : LegacyDduDir;
    private string LegacyDduWorkDir => Path.Combine(_dataDir, "ddu");
    /// <summary>
    /// Script, marcador, log e pacote exportado ficam na pasta protegida (o script roda elevado no Modo Seguro).
    /// Uma limpeza agendada por versão anterior (pasta antiga) continua sendo acompanhada até terminar.
    /// </summary>
    private string DduWorkDir => File.Exists(Path.Combine(LegacyDduWorkDir, "pending.json")) ? LegacyDduWorkDir : SecureDir.PathOf("ddu");
    private string PendingPath => Path.Combine(DduWorkDir, "pending.json");
    private string RanMarkerPath => Path.Combine(DduWorkDir, "ran.txt");
    private static string SystemDir => Environment.GetFolderPath(Environment.SpecialFolder.System);

    private void Progress(string stage, double percent, string message) =>
        _sink.Emit("drivers.progress", new DriversProgress(stage, Math.Round(Math.Clamp(percent, 0, 100), 1), message));

    // ================================================================== dispositivos locais

    public static async Task<List<DisplayDevice>> EnumDisplayDevicesAsync(CancellationToken ct)
    {
        var r = await Proc.RunAsync(Proc.SystemExe("pnputil.exe"), ["/enum-devices", "/class", "Display", "/drivers", "/format", "xml"],
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        var start = r.Output.IndexOf("<?xml", StringComparison.Ordinal);
        if (start < 0)
            throw new ServiceException("pnputil_failed", "Não foi possível listar os drivers de vídeo (pnputil sem saída XML; requer Windows 11 22H2 ou mais novo).");
        return ParseDevices(r.Output[start..]);
    }

    internal static List<DisplayDevice> ParseDevices(string xml)
    {
        var doc = XDocument.Parse(xml);
        var list = new List<DisplayDevice>();
        foreach (var d in doc.Root!.Elements("Device"))
        {
            var id = (string?)d.Attribute("InstanceId") ?? "";
            var drivers = new List<LocalDriver>();
            foreach (var dr in d.Element("MatchingDrivers")?.Elements("DriverName") ?? Enumerable.Empty<XElement>())
            {
                var (date, ver) = SplitDriverVersion((string?)dr.Element("DriverVersion") ?? "");
                drivers.Add(new LocalDriver((string?)dr.Attribute("DriverName") ?? "", (string?)dr.Element("OriginalName"),
                    (string?)dr.Element("ProviderName") ?? "", ver, date, (string?)dr.Element("MatchingDeviceId") ?? "",
                    (string?)dr.Element("Status") ?? ""));
            }
            list.Add(new DisplayDevice(id, (string?)d.Element("DeviceDescription") ?? "", VendorFromInstance(id),
                (string?)d.Element("DriverName"), drivers));
        }
        return list;
    }

    /// <summary>"11/17/2026 32.0.21045.29003" (formato invariável do pnputil XML).</summary>
    internal static (DateTime? Date, string Version) SplitDriverVersion(string s)
    {
        var parts = s.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && DateTime.TryParseExact(parts[0], "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return (d, parts[1]);
        return (null, s.Trim());
    }

    internal static string VendorFromInstance(string instanceId)
    {
        var u = instanceId.ToUpperInvariant();
        if (u.Contains("VEN_10DE")) return "nvidia";
        if (u.Contains("VEN_1002")) return "amd";
        if (u.Contains("VEN_8086")) return "intel";
        return "other";
    }

    /// <summary>GPU principal: dedicada (NVIDIA/AMD) antes da integrada; ignora adaptadores virtuais.</summary>
    internal static DisplayDevice? PrimaryGpu(IEnumerable<DisplayDevice> devices) =>
        devices.Where(d => d.Vendor != "other")
               .OrderBy(d => d.Vendor == "intel" ? 1 : 0)
               .FirstOrDefault();

    /// <summary>NVIDIA: 32.0.15.8157 → 581.57 (últimos 5 dígitos das duas últimas partes).</summary>
    internal static string? NvidiaVersionFromWddm(string wddm)
    {
        var p = wddm.Split('.');
        if (p.Length != 4 || !int.TryParse(p[2], out var a) || !int.TryParse(p[3], out var b) || b > 9999) return null;
        int n = (a % 10) * 10000 + b;
        return (n / 100).ToString(CultureInfo.InvariantCulture) + "." + (n % 100).ToString("00", CultureInfo.InvariantCulture);
    }

    private static bool IsMicrosoftBasic(LocalDriver d) =>
        d.Inf.Equals("display.inf", StringComparison.OrdinalIgnoreCase) || d.Provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase);

    private static string? DateOnly(DateTime? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ================================================================== gpu.versions

    public async Task<GpuVersions> VersionsAsync(CancellationToken ct)
    {
        var devices = await EnumDisplayDevicesAsync(ct).ConfigureAwait(false);
        var gpu = PrimaryGpu(devices) ?? throw new ServiceException("no_gpu", "Nenhuma placa de vídeo NVIDIA, AMD ou Intel foi encontrada.");
        var installed = gpu.Drivers.FirstOrDefault(d => d.Inf.Equals(gpu.InstalledInf, StringComparison.OrdinalIgnoreCase));
        var installedVersion = installed?.Version ?? "";

        var versions = new List<GpuDriverVersion>();
        foreach (var d in gpu.Drivers.Where(d => !IsMicrosoftBasic(d)).GroupBy(d => d.Version).Select(g => g.First()))
        {
            bool isCurrent = d.Inf.Equals(gpu.InstalledInf, StringComparison.OrdinalIgnoreCase);
            var display = gpu.Vendor == "nvidia" && NvidiaVersionFromWddm(d.Version) is { } nv ? $"NVIDIA {nv}" : d.Version;
            versions.Add(new GpuDriverVersion("local:" + d.Inf, display, d.Version, DateOnly(d.Date), "local", !isCurrent, null,
                isCurrent ? "Versão instalada agora." : "Versão já instalada antes neste PC (pacote guardado no Windows)."));
        }

        string? vendorError = null;
        try
        {
            switch (gpu.Vendor)
            {
                case "nvidia":
                    versions.AddRange(await NvidiaVersionsAsync(gpu.Name, versions, ct).ConfigureAwait(false));
                    break;
                case "amd":
                    versions.AddRange(await AmdVersionsAsync(ct).ConfigureAwait(false));
                    break;
                case "intel":
                    versions.Add(new GpuDriverVersion("intel:site", "Intel Graphics (site oficial)", null, null, "vendor", false, IntelArcPage,
                        "A Intel publica o driver na página oficial; o Zeno abre a página para você baixar."));
                    break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            vendorError = "O site do fabricante demorou demais para responder. Mostrando só as versões guardadas neste PC.";
        }
        catch (Exception ex) when (ex is HttpRequestException or ServiceException or JsonException or System.Xml.XmlException)
        {
            Log.Warn("Versões do fabricante: " + ex.Message);
            vendorError = ex is ServiceException se ? se.Message : "Não foi possível consultar o site do fabricante. Mostrando só as versões guardadas neste PC.";
        }

        lock (_lastVersions) _lastVersions = versions;
        var displayInstalled = gpu.Vendor == "nvidia" && NvidiaVersionFromWddm(installedVersion) is { } nvi ? installedVersion : installedVersion;
        return new GpuVersions(new GpuIdentity(gpu.Name, gpu.Vendor, displayInstalled), versions, vendorError);
    }

    // ---------- NVIDIA

    private static string NormalizeNvName(string s) =>
        Regex.Replace(s.Replace("NVIDIA", "", StringComparison.OrdinalIgnoreCase), @"\s+", " ").Trim();

    /// <summary>Acha (psid, pfid) do produto na lista pública que o site da NVIDIA usa (lookupValueSearch TypeID=3).</summary>
    internal static (int Psid, int Pfid)? FindNvidiaProduct(string lookupXml, string gpuName)
    {
        var want = NormalizeNvName(gpuName);
        bool laptop = want.Contains("Laptop", StringComparison.OrdinalIgnoreCase);
        var doc = XDocument.Parse(lookupXml);
        (int, int)? fallback = null;
        foreach (var lv in doc.Descendants("LookupValue"))
        {
            var name = NormalizeNvName((string?)lv.Element("Name") ?? "");
            if (!int.TryParse((string?)lv.Attribute("ParentID"), out var psid) || !int.TryParse((string?)lv.Element("Value"), out var pfid)) continue;
            if (name.Equals(want, StringComparison.OrdinalIgnoreCase)) return (psid, pfid);
            // "GeForce RTX 4060 Laptop GPU" pode aparecer como "GeForce RTX 4060 Laptop GPU" ou sem o sufixo em séries de notebook.
            if (fallback == null && laptop && name.Equals(want.Replace(" Laptop GPU", "", StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase))
                fallback = (psid, pfid);
        }
        return fallback;
    }

    /// <summary>A resposta do DriverManualLookup não é JSON estrito; extrai os campos de cada "downloadInfo".</summary>
    internal static List<(string Version, string? Date, string? DownloadUrl, string? DetailsUrl, string Name)> ParseNvidiaLookup(string body)
    {
        var list = new List<(string, string?, string?, string?, string)>();
        var chunks = body.Split("downloadInfo", StringSplitOptions.None).Skip(1);
        foreach (var c in chunks)
        {
            string? F(string field)
            {
                var m = Regex.Match(c, "\"" + field + "\"\\s*:\\s*\"([^\"]*)\"");
                return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value).Trim() : null;
            }
            var ver = F("Version");
            if (string.IsNullOrEmpty(ver)) continue;
            string? date = null;
            var raw = F("ReleaseDateTime");
            if (raw != null && DateTime.TryParseExact(raw, "ddd MMM dd, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                date = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            list.Add((ver, date, F("DownloadURL"), F("DetailsURL"), F("Name") ?? "GeForce Game Ready Driver"));
        }
        return list;
    }

    private static async Task<List<GpuDriverVersion>> NvidiaVersionsAsync(string gpuName, List<GpuDriverVersion> local, CancellationToken ct)
    {
        var lookup = await Http.GetStringAsync(NvLookupUrl, ct).ConfigureAwait(false);
        var prod = FindNvidiaProduct(lookup, gpuName)
                   ?? throw new ServiceException("vendor_lookup", $"O modelo \"{gpuName}\" não foi encontrado na lista de produtos da NVIDIA. Mostrando só as versões guardadas neste PC.");
        var body = await Http.GetStringAsync(string.Format(CultureInfo.InvariantCulture, NvDriverUrl, prod.Psid, prod.Pfid), ct).ConfigureAwait(false);
        var items = ParseNvidiaLookup(body);
        var localNv = local.Select(l => l.Version.Replace("NVIDIA ", "")).ToHashSet();
        return items
            .Where(i => i.DownloadUrl != null && Uri.TryCreate(i.DownloadUrl, UriKind.Absolute, out var u) && u.Host.EndsWith(".nvidia.com", StringComparison.OrdinalIgnoreCase))
            .Select((i, idx) => new GpuDriverVersion("nvidia:" + i.Version, "NVIDIA " + i.Version, null, i.Date, "vendor", true, i.DetailsUrl ?? i.DownloadUrl,
                (idx == 0 ? "Mais recente no site da NVIDIA. " : "") + i.Name + (localNv.Contains(i.Version) ? " · também guardada neste PC" : "")))
            .ToList();
    }

    // ---------- AMD

    /// <summary>
    /// A AMD bloqueia download automático. Lista as versões recentes a partir das páginas oficiais de notas de versão
    /// (RN-RAD-WIN-AA-M-N), conferindo que cada página existe. installable=false: o app abre a página oficial.
    /// </summary>
    private static async Task<List<GpuDriverVersion>> AmdVersionsAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var candidates = new List<(string Ver, string Url)>();
        for (int back = 0; back < 6; back++)
        {
            var m = now.AddMonths(-back);
            for (int n = 1; n <= 3; n++)
            {
                var ver = $"{m:yy}.{m.Month}.{n}";
                candidates.Add((ver, $"https://www.amd.com/en/resources/support-articles/release-notes/RN-RAD-WIN-{m:yy}-{m.Month}-{n}.html"));
            }
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var checks = candidates.Select(async c =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, c.Url);
                using var resp = await Http.Client.SendAsync(req, cts.Token).ConfigureAwait(false);
                return resp.IsSuccessStatusCode ? c : default;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                return default;
            }
        });
        var found = (await Task.WhenAll(checks).ConfigureAwait(false)).Where(c => c.Ver != null).ToList();
        if (found.Count == 0)
            throw new ServiceException("vendor_lookup", "Não foi possível consultar as versões no site da AMD (o site bloqueia consultas automáticas). Use \"Abrir site\" para escolher a versão na página oficial.");
        var list = found.Select(f => new GpuDriverVersion("amd:" + f.Ver, "AMD Adrenalin " + f.Ver, null, null, "vendor", false, f.Url,
            "Notas oficiais da versão; o download é feito no site da AMD.")).ToList();
        list.Add(new GpuDriverVersion("amd:site", "Página de drivers da AMD", null, null, "vendor", false, AmdDriversPage, "Todas as versões e o instalador automático da AMD."));
        return list;
    }

    // ================================================================== gpu.installVersion

    [LibraryImport("newdev.dll", EntryPoint = "UpdateDriverForPlugAndPlayDevicesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateDriverForPlugAndPlayDevices(IntPtr hwnd, string hardwareId, string fullInfPath, uint flags,
        [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

    private const uint INSTALLFLAG_FORCE = 0x1;

    private sealed record InstallUndo(string Inf, string MatchingDeviceId, string Version);

    public async Task<GpuInstallResult> InstallVersionAsync(string id, bool createRestorePoint, string origin, CancellationToken ct)
    {
        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false))
            throw new ServiceException("busy", "Já há uma instalação ou limpeza de driver em andamento.");
        try
        {
            var devices = await EnumDisplayDevicesAsync(ct).ConfigureAwait(false);
            var gpu = PrimaryGpu(devices) ?? throw new ServiceException("no_gpu", "Nenhuma placa de vídeo encontrada.");
            var current = gpu.Drivers.FirstOrDefault(d => d.Inf.Equals(gpu.InstalledInf, StringComparison.OrdinalIgnoreCase));
            object? undo = current != null && !IsMicrosoftBasic(current) ? new InstallUndo(current.Inf, current.MatchingDeviceId, current.Version) : null;

            if (createRestorePoint)
            {
                Progress("restore_point", 2, "Criando ponto de restauração do sistema...");
                var rp = await Task.Run(() => RestorePoint.Create("Zeno - antes de trocar o driver de vídeo"), ct).ConfigureAwait(false);
                Progress("restore_point", 8, rp.Message);
                if (!rp.Ok) return new GpuInstallResult(false, false, rp.Message + " A troca foi cancelada; desmarque o ponto de restauração para continuar mesmo assim.");
            }

            return await _actions.RunAsync(origin, "gpu.installVersion", "Trocar versão do driver de vídeo", new { id }, undo, async () =>
            {
                GpuInstallResult r;
                if (id.StartsWith("local:", StringComparison.Ordinal))
                {
                    var inf = id[6..];
                    var drv = gpu.Drivers.FirstOrDefault(d => d.Inf.Equals(inf, StringComparison.OrdinalIgnoreCase))
                              ?? throw new ServiceException("not_found", "Esse pacote de driver não está mais neste PC. Atualize a lista.");
                    Progress("install", 20, $"Instalando o driver {drv.Version} guardado neste PC...");
                    r = await Task.Run(() => ForceLocal(drv), ct).ConfigureAwait(false);
                }
                else if (id.StartsWith("nvidia:", StringComparison.Ordinal))
                {
                    r = await InstallNvidiaAsync(id[7..], ct).ConfigureAwait(false);
                }
                else
                {
                    throw new ServiceException("not_installable", "Esta versão é instalada pelo site oficial do fabricante. Use \"Abrir site\".");
                }
                Progress("done", 100, r.Message);
                return r;
            }, r => r.Message).ConfigureAwait(false);
        }
        finally
        {
            _busy.Release();
        }
    }

    private static GpuInstallResult ForceLocal(LocalDriver drv)
    {
        var infPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", drv.Inf);
        if (!File.Exists(infPath)) throw new ServiceException("not_found", "Arquivo do pacote de driver não encontrado: " + drv.Inf);
        if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, drv.MatchingDeviceId, infPath, INSTALLFLAG_FORCE, out var reboot))
        {
            int err = Marshal.GetLastWin32Error();
            var msg = err switch
            {
                5 => "permissão negada (o Zeno precisa estar rodando como administrador)",
                unchecked((int)0xE0000203) => "nenhum dispositivo corresponde a este driver",
                unchecked((int)0xE000022F) => "o Windows recusou o pacote (não é compatível com este dispositivo)",
                _ => $"código 0x{err:X8}",
            };
            throw new ServiceException("install_failed", "Não foi possível instalar o driver: " + msg + ".");
        }
        return new GpuInstallResult(true, reboot, reboot
            ? $"Driver {drv.Version} instalado. Reinicie o PC para concluir."
            : $"Driver {drv.Version} instalado.");
    }

    private async Task<GpuInstallResult> InstallNvidiaAsync(string version, CancellationToken ct)
    {
        GpuDriverVersion? v;
        lock (_lastVersions) v = _lastVersions.FirstOrDefault(x => x.Id == "nvidia:" + version);
        if (v == null)
        {
            await VersionsAsync(ct).ConfigureAwait(false);
            lock (_lastVersions) v = _lastVersions.FirstOrDefault(x => x.Id == "nvidia:" + version);
        }
        if (v == null) throw new ServiceException("not_found", "Versão da NVIDIA não encontrada. Atualize a lista.");

        // A URL de download vem da consulta; DetailsURL vai em v.Url. Refaz a consulta para pegar o DownloadURL.
        var devices = await EnumDisplayDevicesAsync(ct).ConfigureAwait(false);
        var gpu = PrimaryGpu(devices)!;
        var lookup = await Http.GetStringAsync(NvLookupUrl, ct).ConfigureAwait(false);
        var prod = FindNvidiaProduct(lookup, gpu.Name) ?? throw new ServiceException("vendor_lookup", "Modelo não encontrado no site da NVIDIA.");
        var body = await Http.GetStringAsync(string.Format(CultureInfo.InvariantCulture, NvDriverUrl, prod.Psid, prod.Pfid), ct).ConfigureAwait(false);
        var item = ParseNvidiaLookup(body).FirstOrDefault(i => i.Version == version);
        if (item.DownloadUrl == null || !Uri.TryCreate(item.DownloadUrl, UriKind.Absolute, out var url) || !url.Host.EndsWith(".nvidia.com", StringComparison.OrdinalIgnoreCase))
            throw new ServiceException("vendor_lookup", "Link de download da NVIDIA indisponível para esta versão.");

        // Elevado, o instalador fica na pasta protegida: nada sem privilégio consegue trocá-lo depois da checagem da assinatura.
        var dest = Path.Combine(Native.IsAdministrator() ? SecureDir.Ensure("downloads") : Path.Combine(_dataDir, "downloads"), Path.GetFileName(url.LocalPath));
        Progress("download", 10, $"Baixando o driver NVIDIA {version}...");
        await Http.DownloadAsync(url.ToString(), dest, (frac, bytes) =>
            Progress("download", frac < 0 ? 10 : 10 + frac * 50, frac < 0 ? $"Baixando... {bytes / 1048576.0:0} MB" : $"Baixando... {frac * 100:0}%"), ct).ConfigureAwait(false);
        try
        {
            Authenticode.Require(dest, "Driver NVIDIA", "NVIDIA");
        }
        catch
        {
            File.Delete(dest);
            throw;
        }
        Progress("install", 62, "Instalando o driver NVIDIA em modo silencioso (a tela pode piscar)...");
        // -s: silencioso; -noreboot: o Zeno pede o reinício; -noeula: sem a tela de contrato.
        var r = await Proc.RunAsync(dest, ["-s", "-noreboot", "-noeula"], TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
        // O código de saída do instalador não é documentado: confere a versão realmente instalada.
        var after = PrimaryGpu(await EnumDisplayDevicesAsync(ct).ConfigureAwait(false));
        var inst = after?.Drivers.FirstOrDefault(d => d.Inf.Equals(after.InstalledInf, StringComparison.OrdinalIgnoreCase));
        var nowNv = inst != null ? NvidiaVersionFromWddm(inst.Version) : null;
        try
        {
            File.Delete(dest);
        }
        catch (IOException)
        {
        }
        if (nowNv == version)
            return new GpuInstallResult(true, r.ExitCode != 0, r.ExitCode != 0
                ? $"Driver NVIDIA {version} instalado. Reinicie o PC para concluir."
                : $"Driver NVIDIA {version} instalado.");
        if (r.TimedOut) throw new ServiceException("timeout", "O instalador da NVIDIA não terminou em 30 minutos.");
        return new GpuInstallResult(false, true, $"O instalador terminou (código {r.ExitCode}), mas o driver ativo ainda é {nowNv ?? inst?.Version ?? "desconhecido"}. Reinicie o PC e confira; se continuar, instale pelo site da NVIDIA.");
    }

    private async Task<string> UndoInstallAsync(JsonElement data, CancellationToken ct)
    {
        var u = data.Deserialize<InstallUndo>(Json.Options) ?? throw new ServiceException("invalid_undo", "Dados para desfazer inválidos.");
        var devices = await EnumDisplayDevicesAsync(ct).ConfigureAwait(false);
        var gpu = PrimaryGpu(devices) ?? throw new ServiceException("no_gpu", "Nenhuma placa de vídeo encontrada.");
        var drv = gpu.Drivers.FirstOrDefault(d => d.Inf.Equals(u.Inf, StringComparison.OrdinalIgnoreCase))
                  ?? throw new ServiceException("not_found", $"O driver anterior ({u.Version}) não está mais guardado neste PC; reinstale-o pelo site do fabricante.");
        var r = await Task.Run(() => ForceLocal(drv), ct).ConfigureAwait(false);
        return r.Message;
    }

    // ================================================================== DDU

    public DduStatus DduStatus()
    {
        var exe = FindDduExe();
        bool pending = File.Exists(PendingPath) && !File.Exists(RanMarkerPath);
        if (exe == null) return new DduStatus(false, null, null, pending);
        var ver = File.Exists(Path.Combine(DduDir, "version.txt")) ? File.ReadAllText(Path.Combine(DduDir, "version.txt")).Trim() : null;
        return new DduStatus(true, ver, exe, pending);
    }

    private string? FindDduExe() =>
        Directory.Exists(DduDir)
            ? Directory.EnumerateFiles(DduDir, "Display Driver Uninstaller.exe", SearchOption.AllDirectories).FirstOrDefault()
            : null;

    /// <summary>Versão mais recente e página de download a partir da lista oficial da Wagnardsoft.</summary>
    internal static (string Version, string PageUrl)? ParseDduList(string html)
    {
        var m = Regex.Match(html, @"href=""(?<u>[^""]*/content/Download-Display-Driver-Uninstaller-DDU-(?<v>\d+))""[^>]*>[^<]*?(?<full>\d+(?:\.\d+){3})", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            m = Regex.Match(html, @"href=""(?<u>[^""]*/content/Download-Display-Driver-Uninstaller-DDU-(?<v>\d+))""", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
        }
        var url = m.Groups["u"].Value;
        if (url.StartsWith('/')) url = "https://www.wagnardsoft.com" + url;
        var full = m.Groups["full"].Success ? m.Groups["full"].Value : m.Groups["v"].Value;
        return (full, url);
    }

    /// <summary>Link do executável na página da versão (só aceita o próprio domínio wagnardsoft.com).</summary>
    internal static string? ParseDduDownload(string html)
    {
        foreach (Match m in Regex.Matches(html, @"href=""(?<u>[^""]+?\.exe)""", RegexOptions.IgnoreCase))
        {
            var u = System.Net.WebUtility.HtmlDecode(m.Groups["u"].Value);
            if (u.StartsWith('/')) u = "https://www.wagnardsoft.com" + u;
            if (Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                (uri.Host.Equals("www.wagnardsoft.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("wagnardsoft.com", StringComparison.OrdinalIgnoreCase)))
                return uri.ToString();
        }
        return null;
    }

    public async Task<DduStatus> DduPrepareAsync(CancellationToken ct)
    {
        Progress("ddu_download", 2, "Procurando a versão mais recente do DDU no site oficial (wagnardsoft.com)...");
        var list = await Http.GetStringAsync(DduListUrl, ct).ConfigureAwait(false);
        var latest = ParseDduList(list) ?? throw new ServiceException("ddu_lookup", "Não foi possível identificar a versão mais recente do DDU no site oficial. Tente mais tarde.");
        var cur = DduStatus();
        if (cur.Downloaded && cur.Version == latest.Version)
        {
            Progress("done", 100, $"DDU {latest.Version} já está pronto.");
            return cur;
        }
        var page = await Http.GetStringAsync(latest.PageUrl, ct).ConfigureAwait(false);
        var dl = ParseDduDownload(page) ?? throw new ServiceException("ddu_lookup", "Não foi encontrado o link de download na página oficial do DDU. Tente mais tarde.");

        var tmp = Path.Combine(Native.IsAdministrator() ? SecureDir.Ensure("ddu-download") : Path.Combine(ToolsDir, "DDU-download"), Path.GetFileName(new Uri(dl).LocalPath));
        await Http.DownloadAsync(dl, tmp, (f, b) => Progress("ddu_download", f < 0 ? 10 : 5 + f * 75, f < 0 ? $"Baixando o DDU... {b / 1048576.0:0.0} MB" : $"Baixando o DDU... {f * 100:0}%"),
            ct, referer: latest.PageUrl).ConfigureAwait(false);
        try
        {
            Authenticode.Require(tmp, "DDU", "Wagnardsoft", "Wagnard");
            Progress("ddu_extract", 85, "Assinatura conferida. Extraindo...");
            if (Native.IsAdministrator()) SecureDir.Ensure("ddu-tool");
            if (Directory.Exists(DduDir)) Directory.Delete(DduDir, true);
            if (Native.IsAdministrator()) SecureDir.Ensure("ddu-tool");
            else Directory.CreateDirectory(DduDir);
            // O DDU é distribuído como autoextraível 7-Zip: -o<pasta> -y extrai sem perguntas.
            var r = await Proc.RunAsync(tmp, ["-o" + DduDir, "-y"], TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            var exe = FindDduExe() ?? throw new ServiceException("ddu_extract", $"Não foi possível extrair o DDU (código {r.ExitCode}).");
            Authenticode.Require(exe, "DDU", "Wagnardsoft", "Wagnard");
            File.WriteAllText(Path.Combine(DduDir, "version.txt"), latest.Version);
        }
        finally
        {
            try
            {
                Directory.Delete(Path.GetDirectoryName(tmp)!, true);
            }
            catch (IOException)
            {
            }
        }
        Progress("done", 100, $"DDU {latest.Version} pronto.");
        return DduStatus();
    }

    /// <summary>
    /// Confere nos binários do DDU baixado que as opções de linha de comando existem (strings .NET em UTF-16 ou ASCII),
    /// em vez de confiar numa lista fixa que pode mudar entre versões.
    /// </summary>
    internal static List<string> ResolveDduArgs(string dduDir, string vendor)
    {
        var blobs = Directory.EnumerateFiles(dduDir, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllBytes).ToList();
        bool Has(string flag) => blobs.Any(b => Contains(b, flag));
        var clean = vendor switch { "nvidia" => "-cleannvidia", "amd" => "-cleanamd", "intel" => "-cleanintel", _ => throw new ServiceException("invalid_params", "Fabricante inválido.") };
        var missing = new[] { "-silent", clean }.Where(f => !Has(f)).ToList();
        if (missing.Count > 0)
            throw new ServiceException("ddu_flags", $"A versão baixada do DDU não reconhece as opções {string.Join(", ", missing)}. A limpeza automática foi cancelada; use o DDU manualmente.");
        var args = new List<string> { "-silent", clean };
        if (Has("-nosafemodemsg")) args.Add("-nosafemodemsg");
        return args;
    }

    private static bool Contains(byte[] hay, string needle)
    {
        foreach (var enc in new Encoding[] { Encoding.Unicode, Encoding.ASCII })
        {
            var text = enc.GetString(hay);
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private sealed record DduPending(string Vendor, string Afterwards, string? VersionId, string? ExportedDir, RegSnap WuPolicy, string StartedAt, string Origin);

    public async Task<object> DduRunAsync(string vendor, string afterwards, string? versionId, bool createRestorePoint, bool restartNow, string origin, CancellationToken ct)
    {
        if (vendor is not ("nvidia" or "amd" or "intel")) throw new ServiceException("invalid_params", "Fabricante inválido (amd, nvidia ou intel).");
        if (afterwards is not ("none" or "installLatest" or "installVersion")) throw new ServiceException("invalid_params", "Opção \"depois\" inválida.");
        if (afterwards == "installVersion" && string.IsNullOrEmpty(versionId)) throw new ServiceException("invalid_params", "Escolha a versão a instalar depois da limpeza.");
        if (!Native.IsAdministrator()) throw new ServiceException("not_admin", "A limpeza com DDU precisa que o Zeno rode como administrador.");
        if (File.Exists(PendingPath)) throw new ServiceException("busy", "Já há uma limpeza agendada. Reinicie o PC para concluí-la.");
        // Só o DDU da pasta protegida roda elevado. A cópia antiga (pasta do usuário) poderia ter sido adulterada.
        var exe = (Directory.Exists(SecureDduDir) ? Directory.EnumerateFiles(SecureDduDir, "Display Driver Uninstaller.exe", SearchOption.AllDirectories).FirstOrDefault() : null)
                  ?? throw new ServiceException("ddu_missing", "Baixe o DDU de novo pelo Zeno (como administrador). A cópia anterior ficava numa pasta sem proteção e não é usada por segurança.");
        Authenticode.Require(exe, "DDU", "Wagnardsoft", "Wagnard");

        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false))
            throw new ServiceException("busy", "Já há uma instalação ou limpeza de driver em andamento.");
        try
        {
            var args = ResolveDduArgs(SecureDduDir, vendor);

            // 1) ponto de restauração
            if (createRestorePoint)
            {
                Progress("restore_point", 5, "Criando ponto de restauração do sistema...");
                var rp = await Task.Run(() => RestorePoint.Create("Zeno - antes da limpeza do driver de vídeo", 12), ct).ConfigureAwait(false);
                if (!rp.Ok) throw new ServiceException("restore_point_failed", rp.Message + " A limpeza foi cancelada.");
                Progress("restore_point", 10, rp.Message);
            }

            // Pacote para reinstalar depois (o DDU apaga os pacotes do DriverStore): exporta antes.
            var work = SecureDir.Ensure("ddu");
            string? exported = null;
            if (afterwards != "none")
            {
                string? localInf = null;
                if (afterwards == "installVersion" && versionId!.StartsWith("local:", StringComparison.Ordinal)) localInf = versionId[6..];
                if (afterwards == "installLatest" && vendor != "nvidia")
                {
                    var gpu = PrimaryGpu(await EnumDisplayDevicesAsync(ct).ConfigureAwait(false));
                    localInf = gpu?.Drivers.Where(d => !IsMicrosoftBasic(d)).OrderByDescending(d => d.Date).ThenByDescending(d => d.Version).FirstOrDefault()?.Inf;
                    if (localInf == null)
                        throw new ServiceException("no_package", "Não há um pacote de driver guardado para reinstalar depois. Escolha \"Não instalar nada\" e instale pelo site do fabricante.");
                }
                if (localInf != null)
                {
                    exported = Path.Combine(work, "pkg");
                    if (Directory.Exists(exported)) Directory.Delete(exported, true);
                    Directory.CreateDirectory(exported);
                    Progress("export", 15, "Guardando uma cópia do driver para reinstalar depois...");
                    await Proc.RunCheckedAsync(Proc.SystemExe("pnputil.exe"), ["/export-driver", localInf, exported], TimeSpan.FromMinutes(5), ct, "Exportar o driver").ConfigureAwait(false);
                }
            }

            // 2) Windows Update sem drivers (guarda o valor anterior)
            var wu = RegSnap.Capture("HKLM", WuPolicyPath, WuPolicyName);
            var pending = new DduPending(vendor, afterwards, versionId, exported, wu, Iso.Now(), origin);
            var id = _actions.Begin(origin, "gpu.ddu.run", "Remover driver de vídeo (DDU)", new { vendor, afterwards, versionId }, null);
            File.WriteAllText(PendingPath, JsonSerializer.Serialize(pending, Json.Options));
            try
            {
                RegSnap.SetDword("HKLM", WuPolicyPath, WuPolicyName, 1);

                // 3) script de pós-boot
                var script = Path.Combine(work, "zeno-ddu.cmd");
                var ran = Path.Combine(work, "ran.txt");
                if (File.Exists(ran)) File.Delete(ran);
                File.WriteAllText(script, DduScript.Build(new DduScript.Options(exe, args, ran, Path.Combine(work, "ddu-run.log"), SystemDir)), new UTF8Encoding(false));

                // 5) RunOnce com "*" (roda no Modo Seguro) — gravado antes do BCD para nunca entrar no Modo Seguro sem ele.
                using (var k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", true))
                    k.SetValue(DduScript.RunOnceName, DduScript.RunOnceCommand(SystemDir, script), RegistryValueKind.String);

                // 4) Modo Seguro mínimo no próximo boot
                await Proc.RunCheckedAsync(Path.Combine(SystemDir, "bcdedit.exe"), ["/set", "{current}", "safeboot", "minimal"], TimeSpan.FromSeconds(30), ct, "Configurar o Modo Seguro").ConfigureAwait(false);
            }
            catch (Exception prepError)
            {
                // Desfaz a preparação: nada de Modo Seguro pendente. Se o próprio desfazer falhar, a pessoa PRECISA saber.
                var problems = await RollbackPreparationAsync(wu).ConfigureAwait(false);
                TryDelete(PendingPath);
                var detail = problems.Count == 0
                    ? "Falhou na preparação; a preparação foi desfeita."
                    : "Falhou na preparação e o desfazer não foi completo: " + string.Join(" ", problems) + " " + DduScript.ManualExitHelp;
                _actions.Complete(id, detail, keepUndo: false);
                if (problems.Count > 0)
                    throw new ServiceException("ddu_rollback_failed", $"A preparação da limpeza falhou ({prepError.Message}) e não foi possível desfazê-la por completo: {string.Join(" ", problems)} {DduScript.ManualExitHelp}", prepError);
                throw;
            }
            _actions.Complete(id, "Agendada: o PC reinicia no Modo Seguro, o DDU remove o driver e o PC volta ao Windows normal.");

            // 6) reinício só com confirmação do app
            if (restartNow) await RestartAsync(10, CancellationToken.None).ConfigureAwait(false);
            Progress("done", 100, restartNow ? "Reiniciando em 10 segundos..." : "Tudo pronto. Reinicie o PC para começar a limpeza.");
            var msg = restartNow ? "O PC vai reiniciar em 10 segundos no Modo Seguro." : "Tudo pronto. Reinicie o PC para começar a limpeza (ou cancele a limpeza agendada).";
            return new { ok = true, message = msg + " " + DduScript.ManualExitHelp };
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>
    /// Desfaz a preparação do DDU (RunOnce, Modo Seguro no BCD, política do Windows Update).
    /// Retorna os problemas encontrados (vazio = tudo desfeito). Nunca lança.
    /// </summary>
    private static async Task<List<string>> RollbackPreparationAsync(RegSnap wu)
    {
        var problems = new List<string>();
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", true);
            k?.DeleteValue(DduScript.RunOnceName, false);
        }
        catch (Exception ex)
        {
            Log.Warn("Rollback RunOnce: " + ex.Message);
            problems.Add("Não foi possível remover a tarefa de limpeza do próximo login.");
        }
        try
        {
            if (!await ClearSafeBootAsync(CancellationToken.None).ConfigureAwait(false))
                problems.Add("Não foi possível confirmar que o Modo Seguro foi desmarcado do próximo boot.");
        }
        catch (Exception ex)
        {
            Log.Warn("Rollback BCD: " + ex.Message);
            problems.Add("Não foi possível desmarcar o Modo Seguro do próximo boot.");
        }
        try
        {
            wu.Restore();
        }
        catch (Exception ex)
        {
            Log.Warn("Rollback política WU: " + ex.Message);
            problems.Add("Não foi possível restaurar a política de drivers do Windows Update.");
        }
        return problems;
    }

    /// <summary>GUID que o provedor WMI do BCD aceita como "{current}" (carregador do sistema em execução).</summary>
    internal const string BcdCurrentGuid = "{fa926493-6f1c-4193-a414-58f0b2456d1e}";

    /// <summary>
    /// Remove o "safeboot" do BCD e CONFERE. true = não há Modo Seguro pendente.
    /// A conferência usa o provedor WMI do BCD (elemento 0x25000080, independente do idioma); o texto do bcdedit
    /// só é usado se o WMI não responder — e ali só o nome do elemento, que o bcdedit não traduz.
    /// </summary>
    internal static async Task<bool> ClearSafeBootAsync(CancellationToken ct)
    {
        var bcd = Path.Combine(SystemDir, "bcdedit.exe");
        var del = await Proc.RunAsync(bcd, ["/deletevalue", "{current}", "safeboot"], TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        var structured = SafeBootConfiguredViaWmi(BcdCurrentGuid);
        Proc.Result? en = structured.HasValue ? null : await Proc.RunAsync(bcd, ["/enum", "{current}"], TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return SafeBootCleared(del.ExitCode, structured, en?.ExitCode, en?.Output);
    }

    /// <summary>
    /// Decisão (testável): a leitura estruturada manda; sem ela, o /enum confere; sem nenhuma conferência,
    /// nada é dado como limpo — nem quando o /deletevalue disse que deu certo.
    /// </summary>
    internal static bool SafeBootCleared(int deleteExit, bool? wmiConfigured, int? enumExit, string? enumOutput)
    {
        if (wmiConfigured.HasValue) return !wmiConfigured.Value;
        if (enumExit == 0 && enumOutput != null && enumOutput.Contains("{current}", StringComparison.OrdinalIgnoreCase)) return !SafeBootListed(enumOutput);
        _ = deleteExit;
        return false;
    }

    /// <summary>
    /// Lê BcdOSLoaderInteger_SafeBoot (0x25000080) pelo provedor WMI do BCD. null = não deu para ler (sem admin,
    /// provedor indisponível) — nunca é tratado como "não configurado".
    /// </summary>
    internal static bool? SafeBootConfiguredViaWmi(string identifier)
    {
        if (!Guid.TryParse(identifier.Trim('{', '}'), out var guid)) return null;
        try
        {
            var scope = new ManagementScope(@"\\.\root\WMI");
            scope.Connect();
            using var storeClass = new ManagementClass(scope, new ManagementPath("BcdStore"), null);
            using var openStore = storeClass.GetMethodParameters("OpenStore");
            openStore["FilePath"] = "";
            using var storeResult = storeClass.InvokeMethod("OpenStore", openStore, null);
            if (storeResult == null || !Convert.ToBoolean(storeResult["ReturnValue"], CultureInfo.InvariantCulture)) return null;
            using var store = AsManagementObject(storeResult?["Store"], scope);
            if (store == null) return null;
            using (var openObject = store.GetMethodParameters("OpenObject"))
            {
                openObject["Id"] = "{" + guid.ToString("D") + "}";
                using var objectResult = store.InvokeMethod("OpenObject", openObject, null);
                if (objectResult == null || !Convert.ToBoolean(objectResult["ReturnValue"], CultureInfo.InvariantCulture)) return null;
                using var loader = AsManagementObject(objectResult?["Object"], scope);
                if (loader == null) return null;
                using (var getElement = loader.GetMethodParameters("GetElement"))
                {
                    getElement["Type"] = 0x25000080;
                    using var elementResult = loader.InvokeMethod("GetElement", getElement, null);
                    return elementResult != null && Convert.ToBoolean(elementResult["ReturnValue"], CultureInfo.InvariantCulture)
                           && elementResult["Element"] != null;
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException or InvalidCastException or FormatException)
        {
            Log.Warn("Leitura estruturada do BCD indisponível: " + ex.GetType().Name);
            return null;
        }
    }

    private static ManagementObject? AsManagementObject(object? value, ManagementScope scope)
    {
        if (value is ManagementObject instance) return instance;
        if (value is not ManagementBaseObject embedded) return null;
        var path = embedded["__PATH"] as string ?? embedded["__RELPATH"] as string;
        if (string.IsNullOrWhiteSpace(path)) return null;
        return new ManagementObject(scope, new ManagementPath(path), null);
    }

    /// <summary>A saída de "bcdedit /enum {current}" tem o elemento safeboot?</summary>
    internal static bool SafeBootListed(string bcdeditEnumOutput) =>
        bcdeditEnumOutput.Split('\n').Any(l => l.TrimStart().StartsWith("safeboot", StringComparison.OrdinalIgnoreCase)
                                                && !l.TrimStart().StartsWith("safebootalternateshell", StringComparison.OrdinalIgnoreCase));

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Apagar " + Path.GetFileName(path) + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Cancela uma limpeza com DDU agendada que ainda não rodou: desfaz RunOnce, Modo Seguro e política do WU,
    /// e cancela o reinício pendente. Comunica claramente qualquer parte que não pôde ser desfeita.
    /// </summary>
    public async Task<DduCancelResult> DduCancelAsync(string origin, CancellationToken ct)
    {
        if (!File.Exists(PendingPath)) return new DduCancelResult(true, "Não há limpeza do driver agendada.");
        if (File.Exists(RanMarkerPath)) return new DduCancelResult(false, "A limpeza já foi executada no Modo Seguro; não há o que cancelar. O resultado aparece quando o Zeno abrir no Windows normal.");
        if (!Native.IsAdministrator()) throw new ServiceException("not_admin", "Cancelar a limpeza exige o Zeno rodando como administrador.");
        DduPending? p;
        try
        {
            p = JsonSerializer.Deserialize<DduPending>(await File.ReadAllTextAsync(PendingPath, ct).ConfigureAwait(false), Json.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            throw new ServiceException("ddu_pending_invalid", "O registro da limpeza agendada está ilegível. " + DduScript.ManualExitHelp, ex);
        }
        if (p == null) throw new ServiceException("ddu_pending_invalid", "O registro da limpeza agendada está vazio. " + DduScript.ManualExitHelp);

        var id = _actions.Begin(origin, "gpu.ddu.cancel", "Cancelar a limpeza do driver de vídeo agendada", null, null);
        bool aborted = await AbortRestartAsync(ct).ConfigureAwait(false);
        var problems = await RollbackPreparationAsync(p.WuPolicy).ConfigureAwait(false);
        if (problems.Count == 0)
        {
            TryDelete(PendingPath);
            TryDelete(Path.Combine(DduWorkDir, "zeno-ddu.cmd"));
            if (p.ExportedDir != null && Directory.Exists(p.ExportedDir))
            {
                try
                {
                    Directory.Delete(p.ExportedDir, true);
                }
                catch (IOException ex)
                {
                    Log.Warn("Apagar pacote exportado: " + ex.Message);
                }
            }
        }
        var msg = problems.Count == 0
            ? "Limpeza cancelada: o PC não vai entrar no Modo Seguro" + (aborted ? " e o reinício agendado foi cancelado." : ".")
            : "Cancelamento incompleto: " + string.Join(" ", problems) + " " + DduScript.ManualExitHelp;
        _actions.Complete(id, msg);
        return new DduCancelResult(problems.Count == 0, msg);
    }

    /// <summary>Cancela um reinício agendado (shutdown /a). true = havia um e foi cancelado.</summary>
    public static async Task<bool> AbortRestartAsync(CancellationToken ct)
    {
        var r = await Proc.RunAsync(Path.Combine(SystemDir, "shutdown.exe"), ["/a"], TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return r.ExitCode == 0;
    }

    public static async Task<object> RestartAsync(int delaySec, CancellationToken ct)
    {
        delaySec = Math.Clamp(delaySec, 0, 600);
        await Proc.RunCheckedAsync(Path.Combine(SystemDir, "shutdown.exe"),
            ["/r", "/t", delaySec.ToString(CultureInfo.InvariantCulture), "/c", "Zeno: reiniciando o PC"], TimeSpan.FromSeconds(20), ct, "Reiniciar").ConfigureAwait(false);
        return new { ok = true, message = $"O PC vai reiniciar em {delaySec} segundos." };
    }

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    /// <summary>Na inicialização do serviço: conclui uma limpeza com DDU que rodou no último boot.</summary>
    public async Task ResumeAfterBootAsync(CancellationToken ct)
    {
        if (!File.Exists(PendingPath)) return;
        if (GetSystemMetrics(67 /* SM_CLEANBOOT */) != 0)
        {
            // O Zeno abriu no Modo Seguro: rede de segurança caso o script não rode (ex.: outra conta, script apagado).
            // Desmarcar o Modo Seguro aqui não atrapalha o DDU (o script faz o mesmo antes dele) e garante que o próximo boot é normal.
            if (Native.IsAdministrator())
            {
                try
                {
                    bool cleared = await ClearSafeBootAsync(ct).ConfigureAwait(false);
                    Log.Warn(cleared ? "Modo Seguro com limpeza pendente: safeboot removido do próximo boot (rede de segurança)."
                                     : "Modo Seguro com limpeza pendente: NÃO foi possível confirmar a remoção do safeboot. " + DduScript.ManualExitHelp);
                }
                catch (Exception ex) when (ex is ServiceException or IOException)
                {
                    Log.Warn("Rede de segurança do Modo Seguro falhou: " + ex.Message);
                }
            }
            return;
        }
        DduPending? p;
        try
        {
            p = JsonSerializer.Deserialize<DduPending>(File.ReadAllText(PendingPath), Json.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Log.Warn("pending.json do DDU inválido: " + ex.Message);
            return;
        }
        if (p == null) return;
        await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); // o app termina de assinar os eventos

        bool ran = File.Exists(RanMarkerPath);
        var messages = new List<string>();
        bool ok = ran;
        string? marker = null;
        if (ran)
        {
            try { marker = await File.ReadAllTextAsync(RanMarkerPath, ct).ConfigureAwait(false); }
            catch (IOException ex) { Log.Warn("Marcador do DDU: " + ex.Message); }
        }
        if (!ran)
        {
            // Não chegou a rodar (ex.: ninguém entrou no Windows no Modo Seguro). Garante que não fica preso.
            var problems = await RollbackPreparationAsync(p.WuPolicy).ConfigureAwait(false);
            messages.Add("A limpeza não chegou a ser executada no Modo Seguro. Nada foi removido; você pode tentar de novo.");
            if (problems.Count > 0) messages.Add("Atenção: " + string.Join(" ", problems) + " " + DduScript.ManualExitHelp);
        }
        else
        {
            int? rc = marker == null ? null : DduScript.ParseRanMarker(marker);
            if (marker != null && DduScript.IsSafeBootFailedMarker(marker))
            {
                ok = false;
                messages.Add("O script não conseguiu tirar o Windows do Modo Seguro, então o DDU NÃO rodou e o driver não foi removido. " + DduScript.ManualExitHelp);
            }
            else if (marker != null && DduScript.IsStartedMarker(marker))
            {
                ok = false;
                messages.Add("O DDU começou, mas não registrou um código de saída. Pode ter travado ou sido interrompido; a remoção pode estar parcial. O próximo boot já é normal. Verifique o driver antes de tentar novamente.");
            }
            else if (rc == 0 || (rc == null && string.Equals(marker?.Trim(), "ok", StringComparison.OrdinalIgnoreCase)))
            {
                messages.Add("Driver de vídeo removido pelo DDU.");
            }
            else if (rc is not null)
            {
                ok = false;
                messages.Add($"O DDU terminou com o código {rc}: a remoção pode ter ficado incompleta. Veja o log em {Path.Combine(DduWorkDir, "ddu-run.log")}.");
            }
            else
            {
                ok = false;
                messages.Add("O marcador do DDU está ilegível; o resultado da remoção é desconhecido. Não repita antes de verificar o driver.");
            }
            // Confere que não sobrou Modo Seguro no BCD (o script remove; aqui só confirma).
            try
            {
                if (!await ClearSafeBootAsync(ct).ConfigureAwait(false))
                    messages.Add("Não foi possível confirmar que o Modo Seguro foi desmarcado. " + DduScript.ManualExitHelp);
            }
            catch (ServiceException ex)
            {
                messages.Add("Não foi possível conferir o Modo Seguro: " + ex.Message);
            }
            try
            {
                if (marker != null && DduScript.IsSafeBootFailedMarker(marker))
                {
                    // O DDU não rodou: o driver atual continua instalado; não há o que reinstalar.
                }
                else if (p.ExportedDir != null && Directory.Exists(p.ExportedDir))
                {
                    var r = await Proc.RunAsync(Proc.SystemExe("pnputil.exe"), ["/add-driver", Path.Combine(p.ExportedDir, "*.inf"), "/subdirs", "/install"],
                        TimeSpan.FromMinutes(15), ct).ConfigureAwait(false);
                    if (r.ExitCode is 0 or 3010) messages.Add("Driver escolhido reinstalado" + (r.ExitCode == 3010 ? "; reinicie para concluir." : "."));
                    else
                    {
                        ok = false;
                        messages.Add($"Não foi possível reinstalar o driver guardado (código {r.ExitCode}). Instale pelo site do fabricante.");
                    }
                }
                else if (p.Afterwards != "none" && p.Vendor == "nvidia")
                {
                    string? ver = p.Afterwards == "installVersion" && p.VersionId?.StartsWith("nvidia:", StringComparison.Ordinal) == true ? p.VersionId[7..] : null;
                    if (ver == null)
                    {
                        var vs = await VersionsAsync(ct).ConfigureAwait(false);
                        ver = vs.Versions.FirstOrDefault(v => v.Source == "vendor" && v.Installable)?.Id[7..];
                    }
                    if (ver == null) throw new ServiceException("vendor_lookup", "Nenhuma versão da NVIDIA disponível para instalar.");
                    var r = await InstallNvidiaAsync(ver, ct).ConfigureAwait(false);
                    ok &= r.Ok;
                    messages.Add(r.Message);
                }
            }
            catch (Exception ex) when (ex is ServiceException or HttpRequestException or IOException)
            {
                ok = false;
                messages.Add("Instalação do novo driver falhou: " + ex.Message);
            }
            try
            {
                p.WuPolicy.Restore();
            }
            catch (Exception ex)
            {
                Log.Warn("Restaurar política WU: " + ex.Message);
            }
        }

        try
        {
            File.Delete(PendingPath);
            File.Delete(Path.Combine(DduWorkDir, "ran.txt"));
            if (p.ExportedDir != null && Directory.Exists(p.ExportedDir)) Directory.Delete(p.ExportedDir, true);
        }
        catch (IOException ex)
        {
            Log.Warn("Limpeza do DDU: " + ex.Message);
        }
        var message = string.Join(" ", messages);
        var logId = _actions.Begin(p.Origin, "gpu.ddu.done", "Resultado da limpeza do driver de vídeo", null, null);
        _actions.Complete(logId, message);
        _sink.Emit("gpu.ddu.done", new { ok, message });
    }
}
