using System.Security.Principal;
using System.Text;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.SystemOps;

/// <summary>
/// Tarefa agendada que inicia o monitor elevado (<c>zeno-service.exe --mode monitor --pipe</c>) no logon do usuário,
/// sem UAC. Criada pelo instalador (<c>--install-task</c>) ou pela interface ("Concluir configuração", via auxiliar).
/// O monitor só expõe leitura (ver <see cref="MethodPolicy"/>); a tarefa só pode ser alterada por administradores e
/// o usuário só pode lê-la e iniciá-la.
/// </summary>
public static class MonitorTask
{
    public const string Folder = @"\Zeno\";

    public static string NameFor(string userSid) => Folder + "Monitor-" + userSid;

    public static string CurrentUserSid() => WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("SID do usuário indisponível.");

    private static string X(string s) => System.Security.SecurityElement.Escape(s);

    /// <summary>XML da tarefa (testável). <paramref name="presentMon"/> é opcional.</summary>
    public static string Xml(string serviceExe, string userSid, string? presentMon)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(userSid, @"^S-1-(5-21|12-1)(-\d+)+$"))
            throw new ArgumentException("SID inválido.", nameof(userSid));
        var args = "--mode monitor --pipe" + (presentMon != null ? $" --presentmon \"{presentMon}\"" : "");
        // SDDL: SYSTEM e Administradores controlam; o usuário só lê e executa (pode iniciar sob demanda).
        var sddl = $"D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;{userSid})";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Monitor do Zeno (sensores, FPS e diagnósticos). Só leitura; alterações no Windows pedem confirmação do administrador.</Description>
                <SecurityDescriptor>{X(sddl)}</SecurityDescriptor>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{X(userSid)}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{X(userSid)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>6</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{X(serviceExe)}"</Command>
                  <Arguments>{X(args)}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    /// <summary>Registra a tarefa para o usuário atual. Exige administrador.</summary>
    public static object Install(string baseDir)
    {
        if (!Native.IsAdministrator()) throw new ServiceException("not_admin", "Criar o monitor do Zeno exige administrador.");
        var exe = Path.Combine(baseDir, "zeno-service.exe");
        if (!File.Exists(exe)) throw new ServiceException("not_found", "zeno-service.exe não encontrado na pasta do Zeno.");
        if (!IsProtectedInstallDir(baseDir))
            throw new ServiceException("unsafe_location", "O Zeno precisa estar instalado em Arquivos de Programas para criar o monitor elevado (uma pasta que qualquer programa pode alterar não pode iniciar algo como administrador).");
        var pm = Path.Combine(baseDir, "resources", "PresentMon.exe");
        var sid = CurrentUserSid();
        var xml = Xml(exe, sid, File.Exists(pm) ? pm : null);
        var tmp = Path.Combine(Path.GetTempPath(), $"zeno-monitor-{Guid.NewGuid():N}.xml");
        File.WriteAllText(tmp, xml, Encoding.Unicode);
        try
        {
            var r = Proc.RunAsync(Proc.SystemExe("schtasks.exe"), ["/Create", "/TN", NameFor(sid), "/XML", tmp, "/F"], TimeSpan.FromSeconds(30), CancellationToken.None)
                .GetAwaiter().GetResult();
            if (r.ExitCode != 0) throw new ServiceException("task_failed", "Não foi possível criar a tarefa do monitor: " + r.Output.Trim());
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { }
        }
        Log.Info("Tarefa do monitor criada.");
        MigrateLegacyAutostart(baseDir);
        return new { ok = true, message = "Monitor do Zeno configurado. Ele inicia sozinho ao entrar no Windows." };
    }

    public const string LegacyAutostartTask = "Zeno";
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Valor de Run equivalente à tarefa legada (testável).</summary>
    internal static string RunCommand(string baseDir) => $"\"{Path.Combine(baseDir, "zeno.exe")}\" --minimized";

    /// <summary>
    /// Versões antigas iniciavam a interface elevada por uma tarefa "Zeno" (HighestAvailable). Com a interface sem
    /// administrador, troca por HKCU\...\Run do mesmo usuário. Sem a tarefa, não mexe em nada.
    /// </summary>
    internal static void MigrateLegacyAutostart(string baseDir)
    {
        try
        {
            var q = Proc.RunAsync(Proc.SystemExe("schtasks.exe"), ["/Query", "/TN", LegacyAutostartTask], TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();
            if (q.ExitCode != 0) return;
            using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                run.SetValue("Zeno", RunCommand(baseDir), Microsoft.Win32.RegistryValueKind.String);
            var d = Proc.RunAsync(Proc.SystemExe("schtasks.exe"), ["/Delete", "/TN", LegacyAutostartTask, "/F"], TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();
            Log.Info(d.ExitCode == 0 ? "Início automático migrado da tarefa antiga para HKCU Run." : "Início automático gravado em HKCU Run; a tarefa antiga não pôde ser removida.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warn("Migração do início automático: " + ex.Message);
        }
    }

    /// <summary>Remove as tarefas do monitor de todos os usuários (desinstalação). Exige administrador.</summary>
    public static int UninstallAll()
    {
        var q = Proc.RunAsync(Proc.SystemExe("schtasks.exe"), ["/Query", "/FO", "CSV", "/NH"], TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();
        int removed = 0;
        foreach (var name in TaskNames(q.Output))
        {
            var d = Proc.RunAsync(Proc.SystemExe("schtasks.exe"), ["/Delete", "/TN", name, "/F"], TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();
            if (d.ExitCode == 0) removed++;
        }
        return removed;
    }

    /// <summary>Nomes "\Zeno\Monitor-S-1-5-..." na saída CSV do schtasks (primeira coluna).</summary>
    internal static IEnumerable<string> TaskNames(string csv) =>
        csv.Split('\n')
            .Select(l => l.Split(',')[0].Trim().Trim('"'))
            .Where(n => n.StartsWith(Folder + "Monitor-S-1-", StringComparison.OrdinalIgnoreCase)
                        && System.Text.RegularExpressions.Regex.IsMatch(n, @"^\\Zeno\\Monitor-S-1-[\d-]+$"))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Instalação em Program Files (só administradores alteram). Pasta de desenvolvimento não serve.</summary>
    internal static bool IsProtectedInstallDir(string baseDir)
    {
        var full = Path.GetFullPath(baseDir).TrimEnd('\\') + "\\";
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var pf = Environment.GetFolderPath(root);
            if (pf.Length > 0 && full.StartsWith(pf.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
