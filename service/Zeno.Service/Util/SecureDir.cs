using System.Security.AccessControl;
using System.Security.Principal;

namespace Zeno.Service.Util;

/// <summary>
/// Pasta para arquivos que o Zeno executa ELEVADO (script do DDU, DDU, instaladores baixados).
/// %LOCALAPPDATA% é gravável por qualquer processo do usuário: um programa sem privilégio poderia trocar o script
/// ou o executável entre a checagem de assinatura e a execução e ganhar acesso de administrador.
/// Aqui só SYSTEM e Administradores escrevem; Usuários só leem (o app mostra o status).
/// </summary>
public static class SecureDir
{
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier UsersSid = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>%ProgramData%\Zeno\secure (pode ser trocado nos testes).</summary>
    public static string Root { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Zeno", "secure");

    /// <summary>Garante a subpasta protegida e devolve o caminho. Exige administrador.</summary>
    public static string Ensure(string sub)
    {
        if (!Native.IsAdministrator()) throw new Protocol.ServiceException("not_admin", "Esta operação precisa que o Zeno rode como administrador.");
        if (sub.Length == 0 || sub.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || sub.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Subpasta inválida.", nameof(sub));
        EnsureProtected(Root);
        var dir = Path.Combine(Root, sub);
        EnsureProtected(dir);
        return dir;
    }

    /// <summary>Caminho da subpasta sem criar nada (para ler status sem administrador).</summary>
    public static string PathOf(string sub) => Path.Combine(Root, sub);

    /// <summary>
    /// Cria (ou retoma) a pasta com DACL protegida. Pasta pré-criada por outro usuário, ou ponto de junção,
    /// é posta de lado (renomeada) — nunca reaproveitada.
    /// </summary>
    internal static void EnsureProtected(string dir)
    {
        RejectReparseAncestors(dir);
        var info = new DirectoryInfo(dir);
        if (info.Exists && !IsTrusted(info))
        {
            var aside = dir.TrimEnd('\\') + ".untrusted-" + Guid.NewGuid().ToString("N")[..8];
            Log.Warn("Pasta protegida com dono/permissões inesperados; foi posta de lado: " + Path.GetFileName(aside));
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) info.Delete();   // remove só o link, sem seguir
            else Directory.Move(dir, aside);
            info = new DirectoryInfo(dir);
        }
        var sec = new DirectorySecurity();
        sec.SetOwner(AdminsSid);
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(SystemSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(AdminsSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(UsersSid, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        if (!info.Exists) info.Create(sec);
        else info.SetAccessControl(sec);
        if (!IsTrusted(new DirectoryInfo(dir))) throw new Protocol.ServiceException("secure_dir", "Não foi possível proteger a pasta de trabalho do Zeno.");
    }

    /// <summary>Dono é Administradores/SYSTEM, não é link e nenhuma regra dá escrita a quem não é admin/SYSTEM.</summary>
    internal static bool IsTrusted(DirectoryInfo info)
    {
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var sec = info.GetAccessControl();
        var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner == null || !(owner.Equals(AdminsSid) || owner.Equals(SystemSid))) return false;
        return !GrantsWriteToUntrusted(sec.GetAccessRules(true, true, typeof(SecurityIdentifier)));
    }

    private const FileSystemRights WriteLike = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    internal static bool GrantsWriteToUntrusted(AuthorizationRuleCollection rules)
    {
        foreach (FileSystemAccessRule r in rules)
        {
            if (r.AccessControlType != AccessControlType.Allow) continue;
            if (r.IdentityReference is SecurityIdentifier sid && (sid.Equals(SystemSid) || sid.Equals(AdminsSid))) continue;
            if ((r.FileSystemRights & WriteLike) != 0) return true;
        }
        return false;
    }

    private static void RejectReparseAncestors(string dir)
    {
        var d = new DirectoryInfo(dir).Parent;
        while (d != null)
        {
            if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0 && d.Parent != null)
                throw new Protocol.ServiceException("secure_dir", $"A pasta {d.Name} é um link; por segurança o Zeno não grava ali.");
            d = d.Parent;
        }
    }

    /// <summary>
    /// Copia um arquivo para a pasta protegida e confere a assinatura JÁ na cópia (que só admin pode alterar),
    /// eliminando a troca entre checagem e execução.
    /// </summary>
    public static string CopyVerified(string source, string destDir, string what, params string[] signers)
    {
        var dest = Path.Combine(destDir, Path.GetFileName(source));
        File.Copy(source, dest, overwrite: true);
        try
        {
            Authenticode.Require(dest, what, signers);
        }
        catch
        {
            try { File.Delete(dest); } catch (IOException) { }
            throw;
        }
        return dest;
    }
}
