using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Zeno.Service.Fix;
using Zeno.Service.Hardware;

namespace Zeno.Service.SystemOps;

/// <summary>Resultado da tentativa. <see cref="Ok"/> só é true se há de fato um ponto para voltar.</summary>
public sealed record RestorePointResult(RecoveryStatus Status, string Message)
{
    public bool Ok => RiskPolicy.IsRecoverable(Status);
}

/// <summary>Ponto de restauração do sistema (WMI root\default:SystemRestore).</summary>
public static class RestorePoint
{
    private static readonly TimeSpan WindowsThrottle = TimeSpan.FromHours(24);

    /// <summary>
    /// CreateRestorePoint (tipo 10 = DEVICE_DRIVER_INSTALL / 12 = MODIFY_SETTINGS, evento 100 = BEGIN_SYSTEM_CHANGE).
    /// Confere DEPOIS da chamada se um ponto novo apareceu: o Windows responde 0 mesmo quando ignora o pedido
    /// (menos de 24 h desde o último). Nunca informa "criado" sem ver o ponto novo.
    /// </summary>
    public static RestorePointResult Create(string description = "Zeno - antes de instalar drivers", int type = 10)
    {
        try
        {
            var attemptStartedUtc = DateTime.UtcNow;
            var before = LatestUtc();
            var scope = new ManagementScope(@"\\.\root\default");
            scope.Connect();
            using var cls = new ManagementClass(scope, new ManagementPath("SystemRestore"), null);
            using var inParams = cls.GetMethodParameters("CreateRestorePoint");
            inParams["Description"] = description;
            inParams["RestorePointType"] = type;
            inParams["EventType"] = 100;
            using var outParams = cls.InvokeMethod("CreateRestorePoint", inParams, null);
            uint rv = Convert.ToUInt32(outParams["ReturnValue"], CultureInfo.InvariantCulture);
            var r = Evaluate(rv, before, rv == 0 ? LatestUtc() : null, attemptStartedUtc, DateTime.UtcNow);
            Log.Info($"Ponto de restauração: {r.Status} (código {rv}).");
            return r;
        }
        catch (ManagementException ex)
        {
            return Fail(ex.ErrorCode == ManagementStatus.AccessDenied
                ? "Não foi possível criar o ponto de restauração: permissão negada (execute o Zeno como administrador)."
                : "Não foi possível criar o ponto de restauração: " + ex.Message);
        }
        catch (UnauthorizedAccessException)
        {
            return Fail("Não foi possível criar o ponto de restauração: permissão negada (execute o Zeno como administrador).");
        }
        catch (COMException ex)
        {
            return Fail($"Não foi possível criar o ponto de restauração (0x{ex.HResult:X8}).");
        }
    }

    /// <summary>O que uma restauração do Windows faz (mostrado junto com a data do ponto antes da aprovação).</summary>
    public const string Impact =
        "Se for preciso restaurar: programas, drivers e atualizações instalados depois dessa data são removidos e configurações do sistema voltam ao estado daquele momento; documentos, fotos e outros arquivos pessoais não são afetados. O PC reinicia durante a restauração.";

    private static RestorePointResult Fail(string msg)
    {
        Log.Warn(msg);
        return new RestorePointResult(RecoveryStatus.Failed, msg);
    }

    /// <summary>
    /// Interpreta o retorno do WMI e os pontos antes/depois (UTC). Regra:
    /// código != 0 → falhou; ponto novo apareceu → criado; nada novo mas há um com menos de 24 h → reaproveitado;
    /// caso contrário → falhou (Proteção do Sistema desligada ou o Windows recusou).
    /// </summary>
    internal static RestorePointResult Evaluate(uint rv, DateTime? beforeUtc, DateTime? afterUtc, DateTime nowUtc)
        => Evaluate(rv, beforeUtc, afterUtc, beforeUtc ?? nowUtc, nowUtc);

    internal static RestorePointResult Evaluate(uint rv, DateTime? beforeUtc, DateTime? afterUtc, DateTime attemptStartedUtc, DateTime nowUtc)
    {
        if (rv != 0)
        {
            return new RestorePointResult(RecoveryStatus.Failed, rv switch
            {
                1058 => "Não foi possível criar o ponto de restauração: a Proteção do Sistema está desativada (ative-a em \"Criar um ponto de restauração\" no Painel de Controle).",
                0x80070005 => "Não foi possível criar o ponto de restauração: permissão negada (execute o Zeno como administrador).",
                _ => $"Não foi possível criar o ponto de restauração (código {rv}).",
            });
        }
        bool newPoint = afterUtc != null && (beforeUtc is { } before ? afterUtc > before : afterUtc >= attemptStartedUtc.AddSeconds(-2));
        if (newPoint)
            return new RestorePointResult(RecoveryStatus.Created, $"Ponto de restauração criado ({afterUtc!.Value.ToLocalTime():dd/MM/yyyy HH:mm:ss}, horário local). " + Impact);
        if (beforeUtc is { } b && nowUtc - b < WindowsThrottle && nowUtc >= b)
            return new RestorePointResult(RecoveryStatus.RecentExists,
                $"O Windows não criou um ponto novo porque já existe um recente (de {b.ToLocalTime():dd/MM/yyyy HH:mm:ss}, horário local); esse ponto será usado para desfazer. A restauração também pode desfazer alterações feitas depois dessa data. " + Impact);
        return new RestorePointResult(RecoveryStatus.Failed, "O Windows não criou o ponto de restauração. Verifique se a Proteção do Sistema está ativada para a unidade C:.");
    }

    private static DateTime? LatestUtc()
    {
        try
        {
            DateTime? latest = null;
            foreach (var o in SystemInfoProvider.Query("SELECT CreationTime FROM SystemRestore", @"root\default"))
            {
                var s = SystemInfoProvider.Str(o, "CreationTime");
                if (s.Length >= 14 && DateTime.TryParseExact(s[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t))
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
}
