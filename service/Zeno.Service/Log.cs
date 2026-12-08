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
