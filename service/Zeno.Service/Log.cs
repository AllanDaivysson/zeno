using System.Text;

namespace Zeno.Service;

/// <summary>Log simples: stderr (capturado pelo app) + arquivo diário em %LOCALAPPDATA%\Zeno\logs.</summary>
public static class Log
{
    private static readonly object Lock = new();
    private static string? _dir;
    private static bool _stderr = true;

    public static void Init(string? logDir, bool stderr = true)
    {
        _dir = logDir;
        _stderr = stderr;
        if (_dir == null) return;
        try
        {
            Directory.CreateDirectory(_dir);
            SanitizeExistingLogs(_dir);
            // Mantém só os últimos 14 dias de log.
            foreach (var f in Directory.GetFiles(_dir, "service-*.log"))
            {
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f);
            }
        }
        catch (Exception)
        {
            _dir = null;
        }
    }

    /// <summary>Anonimiza dados pessoais em logs existentes sem apagar o restante da evidência nem encurtar retenção.</summary>
    internal static void SanitizeExistingLogs(string dir)
    {
        string? profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var file in Directory.GetFiles(dir, "service-*.log"))
        {
            var temp = file + ".redacting.tmp";
            try
            {
                var content = File.ReadAllText(file, Encoding.UTF8);
                var redacted = Util.Secrets.RedactProfile(content, profile);
                redacted = Util.Secrets.Redact(redacted);
                if (string.Equals(content, redacted, StringComparison.Ordinal)) continue;
                File.WriteAllText(temp, redacted, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
                // Não apaga nem altera o original se a anonimização não puder ser concluída.
                Console.Error.WriteLine("WARN: não foi possível anonimizar um log legado; arquivo preservado.");
            }
        }
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        // Nada de chaves, tokens ou caminho do perfil no log (stderr e arquivo).
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {Util.Secrets.Redact(message)}";
        lock (Lock)
        {
            if (_stderr)
            {
                try { Console.Error.WriteLine(line); } catch (IOException) { _stderr = false; }
            }
            if (_dir != null)
            {
                try
                {
                    File.AppendAllText(Path.Combine(_dir, $"service-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine, Encoding.UTF8);
                }
                catch (IOException)
                {
                    // Arquivo bloqueado momentaneamente: o stderr já recebeu a linha.
                }
                catch (UnauthorizedAccessException)
                {
                    _dir = null;
                }
            }
        }
    }
}
