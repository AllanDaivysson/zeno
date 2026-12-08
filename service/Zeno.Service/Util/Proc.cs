using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Zeno.Service.Protocol;

namespace Zeno.Service.Util;

/// <summary>Execução de ferramentas do Windows (sem shell) com saída capturada, tempo limite e cancelamento.</summary>
public static class Proc
{
    public sealed record Result(int ExitCode, string Output, bool TimedOut);

    public static string SystemExe(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), name);

    /// <summary>
    /// Roda <paramref name="file"/> com os argumentos (cada item é um argumento, nunca interpretado por shell).
    /// Saída padrão e de erro concatenadas. <paramref name="encoding"/> padrão: UTF-8.
    /// </summary>
    public static async Task<Result> RunAsync(string file, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct,
        Encoding? encoding = null, Action<string>? onLine = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding ?? Encoding.UTF8,
            StandardErrorEncoding = encoding ?? Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new Win32Exception("processo não iniciou");
        }
        catch (Win32Exception ex)
        {
            throw new ServiceException("tool_unavailable", $"Não foi possível executar {Path.GetFileName(file)}: {ex.Message}", ex);
        }

        using (proc)
        {
            var sb = new StringBuilder();
            var gate = new object();
            void Line(string? l)
            {
                if (l == null) return;
                lock (gate)
                {
                    if (sb.Length < 2_000_000) sb.AppendLine(l);
                }
                try
                {
                    onLine?.Invoke(l);
                }
                catch (Exception ex)
                {
                    Log.Warn("onLine: " + ex.Message);
                }
            }
            proc.OutputDataReceived += (_, e) => Line(e.Data);
            proc.ErrorDataReceived += (_, e) => Line(e.Data);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            bool timedOut = false;
            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                proc.WaitForExit(); // garante que os eventos de saída terminaram
            }
            catch (OperationCanceledException)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                }
                ct.ThrowIfCancellationRequested();
                timedOut = true;
            }
            string output;
            lock (gate) output = sb.ToString();
            return new Result(timedOut ? -1 : proc.ExitCode, output, timedOut);
        }
    }

    /// <summary>Atalho: roda e lança ServiceException se o código de saída não for 0.</summary>
    public static async Task<string> RunCheckedAsync(string file, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct, string what)
    {
        var r = await RunAsync(file, args, timeout, ct).ConfigureAwait(false);
        if (r.TimedOut) throw new ServiceException("timeout", $"{what}: tempo limite excedido.");
        if (r.ExitCode != 0) throw new ServiceException("command_failed", $"{what} falhou (código {r.ExitCode}): {Truncate(r.Output.Trim(), 400)}");
        return r.Output;
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>Corta no fim, preservando o final (mais útil em logs de ferramentas).</summary>
    public static string Tail(string s, int max) => s.Length <= max ? s : "…" + s[^max..];
}
