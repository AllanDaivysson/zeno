using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Zeno.Service.Hardware;

namespace Zeno.Service.SystemOps;

/// <summary>Ponto de restauração do sistema (WMI root\default:SystemRestore).</summary>
public static class RestorePoint
{
    /// <summary>
    /// CreateRestorePoint (tipo 10 = DEVICE_DRIVER_INSTALL / 12 = MODIFY_SETTINGS, evento 100 = BEGIN_SYSTEM_CHANGE).
    /// O Windows ignora silenciosamente pedidos feitos menos de 24 h após o último ponto; isso é detectado e informado.
    /// </summary>
    public static (bool Ok, string Message) Create(string description = "Zeno - antes de instalar drivers", int type = 10)
    {
        try
        {
            var before = Latest();
            var scope = new ManagementScope(@"\\.\root\default");
            scope.Connect();
            using var cls = new ManagementClass(scope, new ManagementPath("SystemRestore"), null);
            using var inParams = cls.GetMethodParameters("CreateRestorePoint");
            inParams["Description"] = description;
            inParams["RestorePointType"] = type;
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
            var after = Latest();
            if (after != null && after != before) return (true, "Ponto de restauração criado.");
            if (before is { } b && DateTime.Now - b < TimeSpan.FromHours(24))
                return (true, $"O Windows não criou um novo ponto porque já existe um recente ({b:dd/MM HH:mm}); ele pode ser usado para desfazer a alteração.");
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

    private static DateTime? Latest()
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
}
