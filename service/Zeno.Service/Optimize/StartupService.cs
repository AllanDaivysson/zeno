using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Zeno.Service.Data;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.Optimize;

public sealed record StartupItem(string Id, string Name, string? Publisher, string Command, string Location, bool Enabled,
    string? Impact, string? ImpactSource, bool? Signed, string? Icon = null);

/// <summary>
/// Programas na inicialização. Ativar/desativar usa as chaves StartupApproved (mesmo mecanismo do Gerenciador de Tarefas):
/// byte 0 = 0x02 ativado, 0x03 desativado (+ FILETIME). Tarefas agendadas usam Enabled da tarefa. Nunca apaga entradas.
/// </summary>
public sealed partial class StartupService
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32Path = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedBase = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    private sealed record Source(string Location, string Hive, string ApprovedKey);

    private static readonly Source[] RegSources =
    {
        new("HKCU Run", "HKCU", "Run"),
        new("HKLM Run", "HKLM", "Run"),
        new("HKLM Run (32-bit)", "HKLM", "Run32"),
    };

    private readonly ActionLog _actions;

    public StartupService(ActionLog actions)
    {
        _actions = actions;
        _actions.RegisterUndo("startup.setEnabled", (data, ct) =>
        {
            var id = data.GetProperty("id").GetString()!;
            var en = data.GetProperty("enabled").GetBoolean();
            SetEnabledCore(id, en);
            return Task.FromResult(en ? "Item de inicialização ativado de novo." : "Item de inicialização desativado de novo.");
        });
    }

    private static string MakeId(string location, string name) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(location + "|" + name)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (string Location, string Name) ParseId(string id)
    {
        try
        {
            var b = id.Replace('-', '+').Replace('_', '/');
            b = b.PadRight(b.Length + (4 - b.Length % 4) % 4, '=');
            var s = Encoding.UTF8.GetString(Convert.FromBase64String(b));
            var i = s.IndexOf('|');
            if (i > 0) return (s[..i], s[(i + 1)..]);
        }
        catch (FormatException)
        {
        }
        throw new ServiceException("invalid_params", "Item de inicialização inválido.");
    }

    private static RegistryKey HiveKey(string hive) => hive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;

    private static bool ApprovedEnabled(string hive, string approvedKey, string name)
    {
        using var k = HiveKey(hive).OpenSubKey(ApprovedBase + approvedKey);
        return k?.GetValue(name) is not byte[] { Length: > 0 } b || (b[0] & 1) == 0;
    }

    // ------------------------------------------------------------------ list

    public List<StartupItem> List()
    {
        var impacts = BootImpacts();
        var items = new List<StartupItem>();
        foreach (var src in RegSources)
        {
            using var view = RegistryKey.OpenBaseKey(src.Hive == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
            using var k = view.OpenSubKey(src.Location == "HKLM Run (32-bit)" ? Run32Path : RunPath);
            if (k == null) continue;
            foreach (var name in k.GetValueNames())
            {
                if (string.IsNullOrEmpty(name)) continue;
                var cmd = k.GetValue(name)?.ToString() ?? "";
                items.Add(Build(src.Location, name, name, cmd, ApprovedEnabled(src.Hive, src.ApprovedKey, name), impacts));
            }
        }
        foreach (var (loc, dir, hive) in StartupFolders())
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var file = Path.GetFileName(f);
                if (file.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                items.Add(Build(loc, file, Path.GetFileNameWithoutExtension(file), f, ApprovedEnabled(hive, "StartupFolder", file), impacts));
            }
        }
        items.AddRange(ScheduledTasks(impacts));
        return items;
    }

    private static IEnumerable<(string Location, string Dir, string Hive)> StartupFolders()
    {
        yield return ("Pasta Inicializar", Environment.GetFolderPath(Environment.SpecialFolder.Startup), "HKCU");
        yield return ("Pasta Inicializar (todos)", Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "HKLM");
    }

    private static StartupItem Build(string location, string key, string display, string command, bool enabled, Dictionary<string, long> impacts)
    {
        var exe = ExePath(command);
        string? publisher = null;
        bool? signed = null;
        if (exe != null && File.Exists(exe))
        {
            try
            {
                var (valid, signer) = Authenticode.Verify(exe);
                signed = valid;
                publisher = valid ? signer : null;
                publisher ??= FileVersionInfo.GetVersionInfo(exe).CompanyName?.Trim() is { Length: > 0 } c ? c : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        string? impact = null, source = null;
        if (exe != null && impacts.TryGetValue(Path.GetFileName(exe), out var ms))
        {
            impact = ms >= 3000 ? "alto" : ms >= 1000 ? "médio" : "baixo";
            source = $"Atraso de {ms / 1000.0:0.0} s no boot medido pelo Windows (Diagnostics-Performance)";
        }
        var iconFile = exe != null && File.Exists(exe) ? exe : (File.Exists(command) ? command : null);
        return new StartupItem(MakeId(location, key), display, publisher, command, location, enabled, impact, source, signed, IconExtractor.DataUrl(iconFile, 48));
    }

    /// <summary>Executável de uma linha de comando do Run: "C:\x y\a.exe" -arg ou C:\a.exe -arg.</summary>
    internal static string? ExePath(string command)
    {
        var c = Environment.ExpandEnvironmentVariables(command.Trim());
        if (c.Length == 0) return null;
        if (c[0] == '"')
        {
            var end = c.IndexOf('"', 1);
            return end > 1 ? c[1..end] : null;
        }
        var m = ExeRegex().Match(c);
        return m.Success ? m.Value.Trim() : c.Split(' ')[0];
    }

    [GeneratedRegex(@"^.+?\.(exe|cmd|bat|lnk|vbs|ps1)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExeRegex();

    /// <summary>Maior atraso de boot por executável nos eventos 101 de Diagnostics-Performance (últimos 30 dias).</summary>
    private static Dictionary<string, long> BootImpacts()
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var since = DateTime.UtcNow.AddDays(-30).ToString("o");
            var q = new EventLogQuery("Microsoft-Windows-Diagnostics-Performance/Operational", PathType.LogName,
                $"*[System[(EventID=101) and TimeCreated[@SystemTime>='{since}']]]");
            using var r = new EventLogReader(q);
            EventRecord? e;
            int n = 0;
            while ((e = r.ReadEvent()) != null && n++ < 2000)
            {
                using (e)
                {
                    // Event 101: FileName (índice 2-3) e DegradationTime. Lê por nome via XML para não depender de índices.
                    var xml = e.ToXml();
                    var file = Regex.Match(xml, "<Data Name='FileName'>([^<]*)</Data>").Groups[1].Value;
                    var deg = Regex.Match(xml, "<Data Name='DegradationTime'>(\\d+)</Data>").Groups[1].Value;
                    if (file.Length == 0 || !long.TryParse(deg, out var ms)) continue;
                    var key = file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file : file + ".exe";
                    if (!map.TryGetValue(key, out var old) || ms > old) map[key] = ms;
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            Log.Info("Impacto de inicialização indisponível: " + ex.Message);
        }
        return map;
    }

    // ------------------------------------------------------------------ tarefas agendadas

    private static IEnumerable<StartupItem> ScheduledTasks(Dictionary<string, long> impacts)
    {
        var list = new List<StartupItem>();
        object? svc = null;
        try
        {
            var t = Type.GetTypeFromProgID("Schedule.Service");
            if (t == null) return list;
            svc = Activator.CreateInstance(t);
            dynamic s = svc!;
            s.Connect();
            void Walk(dynamic folder)
            {
                string path = folder.Path;
                if (path.StartsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase)) return;
                foreach (dynamic task in folder.GetTasks(1 /* TASK_ENUM_HIDDEN */))
                {
                    try
                    {
                        bool atLogon = false;
                        foreach (dynamic trig in task.Definition.Triggers)
                        {
                            int type = trig.Type;
                            if (type is 8 or 9) atLogon = true; // BOOT, LOGON
                        }
                        if (!atLogon) continue;
                        string cmd = "";
                        foreach (dynamic act in task.Definition.Actions)
                        {
                            if ((int)act.Type == 0) cmd = ((string)act.Path + " " + (string?)act.Arguments).Trim();
                        }
                        string taskPath = task.Path;
                        list.Add(Build("Tarefa agendada", taskPath, (string)task.Name, cmd, (bool)task.Enabled, impacts));
                    }
                    catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
                    {
                        Log.Info("Tarefa ignorada: " + ex.Message);
                    }
                }
                foreach (dynamic sub in folder.GetFolders(0)) Walk(sub);
            }
            Walk(s.GetFolder("\\"));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException)
        {
            Log.Warn("Tarefas agendadas: " + ex.Message);
        }
        finally
        {
            if (svc != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(svc);
        }
        return list;
    }

    // ------------------------------------------------------------------ set

    public object SetEnabled(string id, bool enabled, string origin)
    {
        var item = List().FirstOrDefault(i => i.Id == id) ?? throw new ServiceException("not_found", "Item de inicialização não encontrado. Atualize a lista.");
        if (IsZeno(item))
            throw new ServiceException("is_zeno", "Para mudar a inicialização do próprio Zeno, use Ajustes → \"Iniciar com o Windows\".");
        if (item.Enabled == enabled) return new { ok = true, message = enabled ? "Já está ativado." : "Já está desativado." };
        if (item.Location is "HKLM Run" or "HKLM Run (32-bit)" or "Pasta Inicializar (todos)" or "Tarefa agendada" && !Native.IsAdministrator())
            throw new ServiceException("not_admin", "Este item vale para todos os usuários: o Zeno precisa estar rodando como administrador para alterá-lo.");
        var actId = _actions.Begin(origin, "startup.setEnabled", (enabled ? "Ativar na inicialização: " : "Desativar na inicialização: ") + item.Name,
            new { id, enabled, name = item.Name }, new { id, enabled = item.Enabled });
        try
        {
            SetEnabledCore(id, enabled);
        }
        catch (Exception ex)
        {
            _actions.Complete(actId, "Falhou: " + ex.Message, keepUndo: false);
            throw;
        }
        _actions.Complete(actId, enabled ? "Ativado." : "Desativado (a entrada continua lá; pode reativar quando quiser).");
        return new { ok = true, message = enabled ? $"{item.Name} vai abrir com o Windows." : $"{item.Name} não vai mais abrir com o Windows." };
    }

    private static bool IsZeno(StartupItem i)
    {
        var self = Environment.ProcessPath != null ? Path.GetDirectoryName(Environment.ProcessPath) : null;
        return i.Name.Contains("Zeno", StringComparison.OrdinalIgnoreCase)
               || (self != null && i.Command.Contains(self, StringComparison.OrdinalIgnoreCase));
    }

    internal static byte[] ApprovedValue(bool enabled, DateTime nowUtc)
    {
        var b = new byte[12];
        b[0] = enabled ? (byte)0x02 : (byte)0x03;
        if (!enabled) BitConverter.GetBytes(nowUtc.ToFileTimeUtc()).CopyTo(b, 4);
        return b;
    }

    private static void SetEnabledCore(string id, bool enabled)
    {
        var (loc, name) = ParseId(id);
        if (loc == "Tarefa agendada")
        {
            var t = Type.GetTypeFromProgID("Schedule.Service") ?? throw new ServiceException("unavailable", "Agendador de Tarefas indisponível.");
            dynamic s = Activator.CreateInstance(t)!;
            s.Connect();
            var folder = name.Contains('\\') ? name[..name.LastIndexOf('\\')] : "\\";
            dynamic task = s.GetFolder(folder.Length == 0 ? "\\" : folder).GetTask(name[(name.LastIndexOf('\\') + 1)..]);
            task.Enabled = enabled;
            return;
        }
        string hive, approved;
        switch (loc)
        {
            case "HKCU Run": hive = "HKCU"; approved = "Run"; break;
            case "HKLM Run": hive = "HKLM"; approved = "Run"; break;
            case "HKLM Run (32-bit)": hive = "HKLM"; approved = "Run32"; break;
            case "Pasta Inicializar": hive = "HKCU"; approved = "StartupFolder"; break;
            case "Pasta Inicializar (todos)": hive = "HKLM"; approved = "StartupFolder"; break;
            default: throw new ServiceException("invalid_params", "Local de inicialização desconhecido.");
        }
        using var k = HiveKey(hive).CreateSubKey(ApprovedBase + approved, writable: true);
        k.SetValue(name, ApprovedValue(enabled, DateTime.UtcNow), RegistryValueKind.Binary);
    }
}
