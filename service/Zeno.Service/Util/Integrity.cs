using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Zeno.Service.Util;

/// <summary>
/// Assinatura (HMAC-SHA256) de dados que código elevado grava em lugar que o usuário pode alterar
/// (%LOCALAPPDATA%\Zeno: estado para desfazer, estado do Modo Jogo, ações pendentes da correção com IA).
/// A chave fica em %ProgramData%\Zeno\secure\keys\integrity.key, legível só por SYSTEM e Administradores:
/// um programa comum da conta consegue alterar o banco, mas não consegue produzir uma assinatura válida,
/// e o processo elevado recusa o registro.
/// </summary>
public static class Integrity
{
    private const string Sub = "keys";
    private const string FileName = "integrity.key";
    private static readonly object Gate = new();
    private static byte[]? _key;
    private static bool _loaded;

    private static HashSet<string>? _testClaims;

    /// <summary>Só para testes: chave fixa (null = processo sem chave) e marcas "uma vez" em memória.</summary>
    internal static void SetForTests(byte[]? key)
    {
        lock (Gate)
        {
            _key = key;
            _loaded = true;
            _testClaims = new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>Há chave neste processo (elevado)? Sem chave não se assina nem se verifica.</summary>
    public static bool Available => Key() != null;

    private static byte[]? Key()
    {
        lock (Gate)
        {
            if (_loaded) return _key;
            _loaded = true;
            if (!Native.IsAdministrator()) return null;
            try
            {
                _key = LoadOrCreate(SecureDir.Ensure(Sub));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Protocol.ServiceException or InvalidOperationException)
            {
                Log.Warn("Chave de integridade indisponível: " + ex.Message);
                _key = null;
            }
            return _key;
        }
    }

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    internal static FileSecurity KeyFileSecurity()
    {
        var sec = new FileSecurity();
        sec.SetOwner(AdminsSid);
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        sec.AddAccessRule(new FileSystemAccessRule(SystemSid, FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(AdminsSid, FileSystemRights.FullControl, AccessControlType.Allow));
        return sec;
    }

    /// <summary>Só SYSTEM e Administradores aparecem nas regras (ninguém mais lê a chave).</summary>
    internal static bool OnlyAdmins(AuthorizationRuleCollection rules)
    {
        foreach (FileSystemAccessRule r in rules)
        {
            if (r.AccessControlType != AccessControlType.Allow) continue;
            if (r.IdentityReference is not SecurityIdentifier sid || !(sid.Equals(SystemSid) || sid.Equals(AdminsSid))) return false;
        }
        return true;
    }

    private static byte[] LoadOrCreate(string dir)
    {
        var path = Path.Combine(dir, FileName);
        var info = new FileInfo(path);
        if (info.Exists)
        {
            var rules = info.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
            var bytes = File.ReadAllBytes(path);
            if (OnlyAdmins(rules) && bytes.Length == 32 && (info.Attributes & FileAttributes.ReparsePoint) == 0) return bytes;
            // Permissões erradas: a chave pode ter vazado. Troca (registros antigos deixam de valer).
            Log.Warn("Chave de integridade com permissões inesperadas; uma nova foi gerada.");
            info.Delete();
        }
        var key = RandomNumberGenerator.GetBytes(32);
        using (var fs = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.WriteThrough, KeyFileSecurity()))
            fs.Write(key);
        return key;
    }

    /// <summary>Mensagem canônica: propósito e partes com tamanho, para não haver ambiguidade entre campos.</summary>
    internal static byte[] Message(string purpose, string?[] parts)
    {
        var sb = new StringBuilder("zeno-integrity-v1\n").Append(purpose).Append('\n');
        foreach (var p in parts)
        {
            if (p == null) sb.Append("-1:\n");
            else sb.Append(p.Length).Append(':').Append(p).Append('\n');
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>Assinatura em base64, ou null se este processo não tem a chave.</summary>
    public static string? Sign(string purpose, params string?[] parts)
    {
        var key = Key();
        return key == null ? null : Convert.ToBase64String(HMACSHA256.HashData(key, Message(purpose, parts)));
    }

    /// <summary>true só com chave e assinatura válida.</summary>
    public static bool Verify(string? signature, string purpose, params string?[] parts)
    {
        var key = Key();
        if (key == null || string.IsNullOrEmpty(signature)) return false;
        byte[] given;
        try
        {
            given = Convert.FromBase64String(signature);
        }
        catch (FormatException)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(given, HMACSHA256.HashData(key, Message(purpose, parts)));
    }

    /// <summary>
    /// Marca de "feito uma vez" na pasta protegida (só administradores criam). Usada para assinar registros
    /// antigos uma única vez na atualização: depois disso, registro sem assinatura é sempre recusado.
    /// </summary>
    public static bool TryClaimOnce(string name)
    {
        if (Key() == null) return false;
        lock (Gate)
        {
            if (_testClaims != null) return _testClaims.Add(name);
        }
        try
        {
            var path = Path.Combine(SecureDir.Ensure(Sub), name + ".done");
            using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Protocol.ServiceException)
        {
            return false;
        }
    }
}
