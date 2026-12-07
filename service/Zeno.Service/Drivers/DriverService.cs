using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Zeno.Service.Hardware;
using Zeno.Service.Protocol;

namespace Zeno.Service.Drivers;

/// <summary>
/// Inventário de drivers (WMI), busca de atualizações reais no Windows Update Agent (COM, late binding)
/// e pacotes dos fabricantes via winget. Nada é instalado sem chamada explícita de drivers.install.
/// </summary>
public sealed partial class DriverService : IDisposable
{
    private readonly IMessageSink _sink;
    private readonly StaWorker _wua = new("Zeno.WUA");
    private readonly object _lock = new();
    private Task<object>? _scanTask;
    private Task<object>? _installTask;

    // Objetos IUpdate da última busca; só acessados na thread STA do _wua.
    private readonly Dictionary<string, object> _wuaUpdates = new(StringComparer.OrdinalIgnoreCase);
    private dynamic? _session;

    public DriverService(IMessageSink sink)
    {
        _sink = sink;
    }

    private void Progress(string stage, double percent, string message) =>
        _sink.Emit("drivers.progress", new DriversProgress(stage, Math.Round(Math.Clamp(percent, 0, 100), 1), message));

    // ================================================================== SCAN

    public Task<object> ScanAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            // Uma varredura por vez: chamadas concorrentes recebem o mesmo resultado.
            if (_scanTask is { IsCompleted: false }) return _scanTask;
            if (_installTask is { IsCompleted: false })
                throw new ServiceException("drivers_busy", "Aguarde a instalação de drivers terminar antes de analisar novamente.");
            _scanTask = Task.Run(() => ScanCore(ct), ct);
            return _scanTask;
        }
    }

    private sealed record InvDevice(string DeviceId, string Category, string Name, string Manufacturer, string HardwareId,
        string Version, string? Date, string Provider, string[] AllIds, bool OnlyIfUpdate);

    private sealed record WuUpdate(string UpdateId, string Title, string? Version, string? HardwareId, string? Model,
        string? Manufacturer, string? DriverClass, double? SizeMb, bool Recommended);

    private async Task<object> ScanCore(CancellationToken ct)
    {
        Progress("inventory", 2, "Lendo os drivers instalados...");
        var inventory = Inventory();
        Progress("inventory", 10, $"{inventory.Count} dispositivos encontrados.");

        // Windows Update: a busca é síncrona e pode levar 30–90 s; o progresso é estimado pelo tempo decorrido.
        Progress("windows_update", 12, "Consultando o Windows Update (pode levar até 2 minutos)...");
        var sw = Stopwatch.StartNew();
        var wuTask = _wua.Run(SearchWindowsUpdate);
        while (!wuTask.IsCompleted)
        {
            await Task.WhenAny(wuTask, Task.Delay(1500, ct)).ConfigureAwait(false);
            if (wuTask.IsCompleted) break;
            // Encerrando: Task.Delay cancelado completa na hora — sem isto o laço giraria a 100% de CPU até a busca acabar.
            if (ct.IsCancellationRequested)
            {
                _ = wuTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                ct.ThrowIfCancellationRequested();
            }
            double secs = sw.Elapsed.TotalSeconds;
            double pct = 12 + 70 * (1 - Math.Exp(-secs / 35.0));
            Progress("windows_update", pct, $"Consultando o Windows Update... ({secs:0} s)");
        }

        List<WuUpdate>? updates = null;
        string? wuError = null;
        try
        {
            updates = await wuTask.ConfigureAwait(false);
            Progress("windows_update", 82, $"Windows Update: {updates.Count} atualização(ões) de driver encontrada(s).");
        }
        catch (Exception ex)
        {
            wuError = WuaErrorMessage(ex);
            Log.Warn("Busca no Windows Update falhou: " + ex);
            Progress("windows_update", 82, wuError);
        }

        Progress("vendor", 85, "Verificando softwares dos fabricantes...");
        var devices = new List<DriverDevice>();
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vendorChecked = new Dictionary<string, (VendorPackage Pkg, bool? Installed)>();

        foreach (var d in inventory)
        {
            var ups = new List<DriverUpdate>();
            if (updates != null)
            {
                foreach (var u in updates.Where(u => Matches(u, d)))
                {
                    matched.Add(u.UpdateId);
                    ups.Add(new DriverUpdate(u.UpdateId, u.Title, u.Version, "windows_update", u.SizeMb, u.Recommended));
                }
            }

            // Dispositivos genéricos (driver da Microsoft, monitores) só aparecem se houver atualização para eles.
            if (d.OnlyIfUpdate && ups.Count == 0) continue;

            string status = updates == null ? "unknown" : ups.Count > 0 ? "update_available" : "up_to_date";
            var notes = new List<string>();
            if (wuError != null) notes.Add(wuError);

            if (d.Category == "gpu")
            {
                var vendor = SystemInfoProvider.VendorOf(d.Name, d.Manufacturer);
                if (Winget.GpuVendorPackages.TryGetValue(vendor, out var pkg))
                {
                    if (!vendorChecked.TryGetValue(vendor, out var vc))
                    {
                        vc = (pkg, await Winget.IsInstalledAsync(pkg, ct).ConfigureAwait(false));
                        vendorChecked[vendor] = vc;
                    }
                    if (vc.Installed == true)
                    {
                        notes.Add($"{pkg.Name} já está instalado: use-o para obter o driver de vídeo mais recente do fabricante (geralmente mais novo e com otimizações para jogos que o do Windows Update).");
                    }
                    else
                    {
                        ups.Add(new DriverUpdate("winget:" + pkg.PackageId, $"{pkg.Name} (software oficial do fabricante)", null, "winget", null, false));
                        notes.Add($"O driver mais novo do fabricante vem pelo {pkg.Name}, que pode ser instalado por aqui (via winget). Depois, abra-o para atualizar o driver de vídeo.");
                        if (vc.Installed == null) notes.Add("Não foi possível verificar se ele já está instalado (winget indisponível).");
                    }
                }
                else if (vendor == "amd")
                {
                    notes.Add(AmdSoftwareInstalled()
                        ? "O AMD Software: Adrenalin Edition está instalado: abra-o e use \"Verificar atualizações\" para obter o driver AMD mais novo (geralmente mais recente que o do Windows Update)."
                        : "O driver AMD mais novo vem pelo AMD Software: Adrenalin Edition, baixado em amd.com/pt/support (ele não está disponível no winget). O Windows Update costuma oferecer versões mais antigas.");
                }
            }
            else
            {
                notes.Add(CategoryTip(d));
            }

            devices.Add(new DriverDevice(d.Category, d.Name, d.Manufacturer, d.HardwareId, d.Version, d.Date, status, ups,
                string.Join(" ", notes.Where(n => !string.IsNullOrWhiteSpace(n)))));
        }

        // Atualizações de driver do Windows Update que não casaram com nenhum dispositivo listado.
        if (updates != null)
        {
            foreach (var u in updates.Where(u => !matched.Contains(u.UpdateId)))
            {
                var cat = CategoryFromWuClass(u.DriverClass);
                devices.Add(new DriverDevice(cat, u.Model ?? u.Title, u.Manufacturer ?? "", u.HardwareId ?? "", "", null, "update_available",
                    new[] { new DriverUpdate(u.UpdateId, u.Title, u.Version, "windows_update", u.SizeMb, u.Recommended) },
                    "Atualização oferecida pelo Windows Update para um dispositivo que não aparece no inventário (pode estar desconectado ou sem driver)."));
            }
        }

        var ordered = devices
            .OrderBy(d => CategoryOrder(d.Category))
            .ThenByDescending(d => d.Status == "update_available")
            .ThenBy(d => d.DeviceName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        Progress("done", 100, "Análise concluída.");
        return new { devices = ordered, scannedAt = Iso.Now() };
    }

    private static int CategoryOrder(string c) => c switch
    {
        "gpu" => 0, "chipset" => 1, "network" => 2, "storage" => 3, "audio" => 4, _ => 5,
    };

    private static string CategoryTip(InvDevice d) => d.Category switch
    {
        "chipset" => "Drivers de chipset do fabricante (Intel/AMD) ou do site da placa-mãe costumam ser mais novos que os do Windows Update e podem melhorar a estabilidade.",
        "network" => "Drivers de rede atualizados corrigem quedas de conexão e reduzem latência em jogos online.",
        "storage" => "Para SSDs, além do driver, mantenha o firmware atualizado pela ferramenta do fabricante.",
        "audio" => "O driver de áudio do fabricante da placa-mãe pode trazer recursos extras (ex.: painel Realtek).",
        _ => "",
    };

    private static string CategoryFromWuClass(string? cls) => (cls ?? "").ToUpperInvariant() switch
    {
        "DISPLAY" => "gpu",
        "NET" => "network",
        "SYSTEM" => "chipset",
        "MEDIA" => "audio",
        "HDC" or "SCSIADAPTER" => "storage",
        _ => "other",
    };

    private static bool Matches(WuUpdate u, InvDevice d)
    {
        if (!string.IsNullOrEmpty(u.HardwareId) && d.AllIds.Any(id => string.Equals(id, u.HardwareId, StringComparison.OrdinalIgnoreCase)))
            return true;
        return !string.IsNullOrEmpty(u.Model) && string.Equals(u.Model.Trim(), d.Name.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool AmdSoftwareInstalled()
    {
        foreach (var root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            using var k = Registry.LocalMachine.OpenSubKey(root);
            if (k == null) continue;
            foreach (var sub in k.GetSubKeyNames())
            {
                using var s = k.OpenSubKey(sub);
                if (s?.GetValue("DisplayName") is string name && name.StartsWith("AMD Software", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ inventário WMI

    private static readonly Dictionary<string, string> ClassToCategory = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DISPLAY"] = "gpu",
        ["NET"] = "network",
        ["SYSTEM"] = "chipset",
        ["MEDIA"] = "audio",
        ["HDC"] = "storage",
        ["SCSIADAPTER"] = "storage",
        ["USB"] = "chipset",
        ["BLUETOOTH"] = "other",
        ["MONITOR"] = "other",
    };

    private static List<InvDevice> Inventory()
    {
        var idsByDevice = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in SystemInfoProvider.Query("SELECT DeviceID, HardwareID, CompatibleID FROM Win32_PnPEntity"))
        {
            var id = SystemInfoProvider.Str(o, "DeviceID");
            if (id.Length == 0) continue;
            var ids = new List<string>();
            if (o["HardwareID"] is string[] h) ids.AddRange(h);
            // O Windows Update também casa drivers por IDs compatíveis (ex.: PCI\VEN_8086&DEV_3EC2 da ponte do host).
            if (o["CompatibleID"] is string[] c) ids.AddRange(c);
            idsByDevice[id] = ids.ToArray();
        }

        var list = new List<InvDevice>();
        foreach (var o in SystemInfoProvider.Query("SELECT DeviceID, DeviceName, DeviceClass, Manufacturer, HardWareID, DriverVersion, DriverDate, DriverProviderName FROM Win32_PnPSignedDriver"))
        {
            var cls = SystemInfoProvider.Str(o, "DeviceClass");
            if (!ClassToCategory.TryGetValue(cls, out var cat)) continue;
            var name = SystemInfoProvider.Str(o, "DeviceName");
            var deviceId = SystemInfoProvider.Str(o, "DeviceID");
            var hwid = SystemInfoProvider.Str(o, "HardWareID");
            if (name.Length == 0 || deviceId.Length == 0) continue;
            if (!IsPhysical(cls, deviceId)) continue;
            var provider = SystemInfoProvider.Str(o, "DriverProviderName");
            // Dispositivos de sistema com driver genérico da Microsoft (barramentos, pontes) e monitores só interessam
            // se o Windows Update oferecer um driver do fabricante para eles.
            bool onlyIfUpdate = cls.Equals("MONITOR", StringComparison.OrdinalIgnoreCase)
                                || (cat == "chipset" && provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase));
            idsByDevice.TryGetValue(deviceId, out var all);
            var allIds = (all ?? Array.Empty<string>()).Append(hwid).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            list.Add(new InvDevice(deviceId, cat, name, SystemInfoProvider.Str(o, "Manufacturer"), hwid,
                SystemInfoProvider.Str(o, "DriverVersion"), SystemInfoProvider.CimDate(SystemInfoProvider.Str(o, "DriverDate")), provider, allIds, onlyIfUpdate));
        }
        return list;
    }

    /// <summary>Mantém só hardware físico (PCI, HD Audio, USB), descartando dispositivos virtuais (ROOT\, SWD\ ...).</summary>
    private static bool IsPhysical(string cls, string deviceId)
    {
        bool pci = deviceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase);
        bool hda = deviceId.StartsWith("HDAUDIO\\", StringComparison.OrdinalIgnoreCase);
        bool usb = deviceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase);
        return cls.ToUpperInvariant() switch
        {
            "MEDIA" => hda || usb,
            "NET" or "BLUETOOTH" => pci || usb,
            "MONITOR" => deviceId.StartsWith("DISPLAY\\", StringComparison.OrdinalIgnoreCase),
            _ => pci,
        };
    }

    // ------------------------------------------------------------------ Windows Update Agent (thread STA)

    [GeneratedRegex(@"(\d+\.\d+\.\d+\.\d+)(?!.*\d+\.\d+\.\d+\.\d+)")]
    private static partial Regex VersionRegex();

    private dynamic Session()
    {
        if (_session != null) return _session;
        var type = Type.GetTypeFromProgID("Microsoft.Update.Session")
                   ?? throw new ServiceException("wua_unavailable", "O Windows Update Agent não está disponível neste sistema.");
        dynamic s = Activator.CreateInstance(type)!;
        s.ClientApplicationID = "Zeno";
        _session = s;
        return s;
    }

    private List<WuUpdate> SearchWindowsUpdate()
    {
        dynamic searcher = Session().CreateUpdateSearcher();
        searcher.Online = true;
        dynamic result = searcher.Search("IsInstalled=0 and Type='Driver'");
        _wuaUpdates.Clear();
        var list = new List<WuUpdate>();
        int count = result.Updates.Count;
        for (int i = 0; i < count; i++)
        {
            dynamic u = result.Updates.Item(i);
            string id = u.Identity.UpdateID;
            string title = u.Title ?? "";
            _wuaUpdates[id] = u;
            double? size = null;
            try
            {
                decimal bytes = u.MaxDownloadSize;
                // Pacotes de driver pequenos (ex.: INF de monitor) têm poucos KB: nunca reporta "0 MB".
                if (bytes > 0) size = Math.Max(0.01, Math.Round((double)bytes / (1024 * 1024), 2));
            }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                size = null;
            }
            var vm = VersionRegex().Match(title);
            list.Add(new WuUpdate(id, title, vm.Success ? vm.Groups[1].Value : null,
                (string?)u.DriverHardwareID, (string?)u.DriverModel, (string?)u.DriverManufacturer, (string?)u.DriverClass,
                size, (bool)u.AutoSelectOnWebSites && !(bool)u.BrowseOnly));
        }
        return list;
    }

    private static string WuaErrorMessage(Exception ex)
    {
        int hr = ex is COMException ce ? ce.HResult : ex.InnerException is COMException ie ? ie.HResult : 0;
        return hr switch
        {
            unchecked((int)0x8024402C) or unchecked((int)0x80072EE7) or unchecked((int)0x80072EFD) or unchecked((int)0x80072EE2) or unchecked((int)0x8024401C)
                => "Não foi possível acessar o Windows Update (sem conexão com a internet?).",
            unchecked((int)0x80240044) => "O Windows Update negou o acesso: execute o Zeno como administrador.",
            unchecked((int)0x8024A000) or unchecked((int)0x80240016) => "O Windows Update está ocupado com outra operação. Tente novamente em alguns minutos.",
            unchecked((int)0x80070422) => "O serviço Windows Update está desativado. Ative-o em services.msc para verificar atualizações de driver.",
            0 when ex is ServiceException se => se.Message,
            0 => "Não foi possível consultar o Windows Update: " + ex.Message,
            _ => $"Não foi possível consultar o Windows Update (código 0x{hr:X8}).",
        };
    }

    // ================================================================== INSTALL

    public Task<object> InstallAsync(IReadOnlyList<string> updateIds, bool createRestorePoint, CancellationToken ct)
    {
        if (updateIds.Count == 0) throw new ServiceException("invalid_params", "Nenhuma atualização selecionada.");
        foreach (var id in updateIds)
        {
            bool ok = id.StartsWith("winget:", StringComparison.Ordinal)
                ? Winget.GpuVendorPackages.Values.Any(p => "winget:" + p.PackageId == id)
                : Guid.TryParse(id, out _);
            if (!ok) throw new ServiceException("invalid_params", $"Identificador de atualização inválido: {id}.");
        }
        lock (_lock)
        {
            if (_installTask is { IsCompleted: false })
                throw new ServiceException("drivers_busy", "Já existe uma instalação de drivers em andamento.");
            if (_scanTask is { IsCompleted: false })
                throw new ServiceException("drivers_busy", "Aguarde a análise de drivers terminar antes de instalar.");
            _installTask = Task.Run(() => InstallCore(updateIds, createRestorePoint, ct), ct);
            return _installTask;
        }
    }

    private async Task<object> InstallCore(IReadOnlyList<string> ids, bool createRestorePoint, CancellationToken ct)
    {
        if (createRestorePoint)
        {
            Progress("restore_point", 2, "Criando ponto de restauração do sistema...");
            var (ok, msg) = await Task.Run(CreateRestorePoint, ct).ConfigureAwait(false);
            if (!ok)
            {
                Progress("restore_point", 5, msg);
                throw new ServiceException("restore_point_failed", msg + " Para instalar mesmo assim, desmarque \"Criar ponto de restauração\".");
            }
            Progress("restore_point", 8, msg);
        }

        var results = new List<DriverInstallResult>();
        int total = ids.Count;
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var id = ids[i];
            double start = 10 + 90.0 * i / total, span = 90.0 / total;
            if (id.StartsWith("winget:", StringComparison.Ordinal))
            {
                var pkg = Winget.GpuVendorPackages.Values.First(p => "winget:" + p.PackageId == id);
                Progress("install", start, $"Instalando {pkg.Name} via winget ({i + 1}/{total})...");
                var r = await Winget.RunAsync(Winget.InstallArgs(pkg), TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
                if (r == null)
                {
                    results.Add(new DriverInstallResult(id, false, false, "O winget não está disponível neste computador (instale o \"Instalador de Aplicativo\" pela Microsoft Store)."));
                }
                else
                {
                    var (ok, reboot, msg) = Winget.Interpret(r.ExitCode, pkg.Name);
                    if (!ok) Log.Warn($"winget install {pkg.PackageId} saiu com 0x{r.ExitCode:X8}: {r.Output}");
                    results.Add(new DriverInstallResult(id, ok, reboot, msg));
                }
            }
            else
            {
                var res = await _wua.Run(() => InstallWindowsUpdate(id, (frac, msg) => Progress("install", start + span * frac, msg), i + 1, total)).ConfigureAwait(false);
                results.Add(res);
            }
            Progress("install", start + span, results[^1].Message);
        }
        Progress("done", 100, results.All(r => r.Ok) ? "Instalação concluída." : "Instalação concluída com falhas.");
        return new { results };
    }

    /// <summary>Baixa e instala uma atualização do Windows Update. Executa na thread STA.</summary>
    private DriverInstallResult InstallWindowsUpdate(string id, Action<double, string> progress, int index, int total)
    {
        try
        {
            var session = Session();
            if (!_wuaUpdates.TryGetValue(id, out var cached))
            {
                progress(0.05, $"Localizando a atualização no Windows Update ({index}/{total})...");
                dynamic searcher = session.CreateUpdateSearcher();
                dynamic found = searcher.Search($"UpdateID='{Guid.Parse(id):D}'");
                if ((int)found.Updates.Count == 0)
                    return new DriverInstallResult(id, false, false, "A atualização não está mais disponível no Windows Update. Analise o PC novamente.");
                cached = found.Updates.Item(0);
                _wuaUpdates[id] = cached;
            }
            dynamic update = cached;
            string title = update.Title;
            if (!(bool)update.EulaAccepted) update.AcceptEula();

            var collType = Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!;
            dynamic coll = Activator.CreateInstance(collType)!;
            coll.Add(update);

            if (!(bool)update.IsDownloaded)
            {
                progress(0.1, $"Baixando: {title} ({index}/{total})...");
                dynamic downloader = session.CreateUpdateDownloader();
                downloader.Updates = coll;
                dynamic dres = downloader.Download();
                int dcode = dres.ResultCode;
                if (dcode != 2 && dcode != 3)
                    return new DriverInstallResult(id, false, false, $"Falha ao baixar \"{title}\" (código {dcode}, HRESULT 0x{(int)dres.HResult:X8}).");
            }

            progress(0.5, $"Instalando: {title} ({index}/{total})...");
            dynamic installer = session.CreateUpdateInstaller();
            if ((bool)installer.IsBusy)
                return new DriverInstallResult(id, false, false, "O Windows Update já está instalando outra atualização. Tente novamente mais tarde.");
            installer.Updates = coll;
            dynamic ires = installer.Install();
            dynamic ur = ires.GetUpdateResult(0);
            int code = ur.ResultCode;
            bool reboot = (bool)ur.RebootRequired || (bool)ires.RebootRequired;
            return code switch
            {
                2 => new DriverInstallResult(id, true, reboot, reboot ? $"\"{title}\" instalado. Reinicie o computador para concluir." : $"\"{title}\" instalado com sucesso."),
                3 => new DriverInstallResult(id, true, reboot, $"\"{title}\" instalado com avisos."),
                5 => new DriverInstallResult(id, false, false, $"A instalação de \"{title}\" foi cancelada."),
                _ => new DriverInstallResult(id, false, reboot, $"Falha ao instalar \"{title}\" (HRESULT 0x{(int)ur.HResult:X8})."),
            };
        }
        catch (COMException ex)
        {
            Log.Warn($"Instalação {id} falhou: {ex}");
            return new DriverInstallResult(id, false, false, InstallErrorMessage(ex.HResult));
        }
        catch (Exception ex)
        {
            // Ex.: RuntimeBinderException/InvalidCastException de uma propriedade COM inesperada. Sem isto a exceção
            // derrubava o drivers.install inteiro e os resultados dos itens já instalados se perdiam.
            Log.Warn($"Instalação {id} falhou: {ex}");
            return new DriverInstallResult(id, false, false, "Falha inesperada ao instalar esta atualização: " + ex.Message);
        }
    }

    private static string InstallErrorMessage(int hr) => hr switch
    {
        unchecked((int)0x80240044) or unchecked((int)0x80070005) => "Permissão negada: o Zeno precisa estar rodando como administrador para instalar drivers.",
        unchecked((int)0x80240016) => "Outra instalação do Windows Update está em andamento. Tente novamente mais tarde.",
        unchecked((int)0x8024402C) or unchecked((int)0x80072EE7) or unchecked((int)0x80072EFD) => "Sem conexão com o Windows Update.",
        unchecked((int)0x80240024) => "A atualização não está mais disponível. Analise o PC novamente.",
        _ => $"Falha ao instalar (código 0x{hr:X8}).",
    };

    // ------------------------------------------------------------------ ponto de restauração

    /// <summary>
    /// WMI root\default:SystemRestore.CreateRestorePoint (tipo 10 = DEVICE_DRIVER_INSTALL, evento 100 = BEGIN_SYSTEM_CHANGE).
    /// O Windows ignora silenciosamente pedidos feitos menos de 24 h após o último ponto; isso é detectado e informado.
    /// </summary>
    private static (bool Ok, string Message) CreateRestorePoint()
    {
        try
        {
            var before = LatestRestorePoint();
            var scope = new ManagementScope(@"\\.\root\default");
            scope.Connect();
            using var cls = new ManagementClass(scope, new ManagementPath("SystemRestore"), null);
            using var inParams = cls.GetMethodParameters("CreateRestorePoint");
            inParams["Description"] = "Zeno - antes de instalar drivers";
            inParams["RestorePointType"] = 10;
            inParams["EventType"] = 100;
            using var outParams = cls.InvokeMethod("CreateRestorePoint", inParams, null);
            uint rv = Convert.ToUInt32(outParams["ReturnValue"], CultureInfo.InvariantCulture);
            if (rv != 0)
            {
                return (false, rv switch
                {
                    1058 => "Não foi possível criar o ponto de restauração: a Proteção do Sistema está desativada (ative-a em \"Criar um ponto de restauração\" no Painel de Controle).",
                    0x80070005 => "Não foi possível criar o ponto de restauração: permissão negada (execute o Zeno como administrador).",
                    _ => $"Não foi possível criar o ponto de restauração (código {rv}).",
                });
            }
            var after = LatestRestorePoint();
            if (after != null && after != before) return (true, "Ponto de restauração criado.");
            if (before is { } b && DateTime.Now - b < TimeSpan.FromHours(24))
                return (true, $"O Windows não criou um novo ponto porque já existe um recente ({b:dd/MM HH:mm}); ele pode ser usado para desfazer a instalação.");
            return (false, "O Windows não criou o ponto de restauração. Verifique se a Proteção do Sistema está ativada para a unidade C:.");
        }
        catch (ManagementException ex)
        {
            return (false, ex.ErrorCode == ManagementStatus.AccessDenied
                ? "Não foi possível criar o ponto de restauração: permissão negada (execute o Zeno como administrador)."
                : "Não foi possível criar o ponto de restauração: " + ex.Message);
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "Não foi possível criar o ponto de restauração: permissão negada (execute o Zeno como administrador).");
        }
        catch (COMException ex)
        {
            return (false, $"Não foi possível criar o ponto de restauração (0x{ex.HResult:X8}).");
        }
    }

    private static DateTime? LatestRestorePoint()
    {
        try
        {
            DateTime? latest = null;
            foreach (var o in SystemInfoProvider.Query("SELECT CreationTime FROM SystemRestore", @"root\default"))
            {
                var s = SystemInfoProvider.Str(o, "CreationTime");
                if (s.Length >= 14 && DateTime.TryParseExact(s[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t))
                {
                    if (latest == null || t > latest) latest = t;
                }
            }
            return latest;
        }
        catch (ManagementException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose() => _wua.Dispose();
}
