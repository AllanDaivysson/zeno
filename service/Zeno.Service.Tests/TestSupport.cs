using System.Diagnostics;
using Zeno.Service.Util;

namespace Zeno.Service.Tests;

/// <summary>Teste que só faz sentido como administrador. Sem admin aparece como IGNORADO (nunca como aprovado).</summary>
public sealed class AdminFactAttribute : FactAttribute
{
    public AdminFactAttribute()
    {
        if (!Native.IsAdministrator()) Skip = "Precisa rodar como administrador (não executado nesta sessão).";
    }
}

/// <summary>
/// Executável substituto para testes de integração: registra "nome args" num log e sai com o código pedido
/// em ZENO_STUB_RC_&lt;nome&gt;. Compilado uma vez com o csc do .NET Framework (via Windows PowerShell).
/// </summary>
public static class StubExe
{
    private static readonly Lazy<string> Built = new(Build);

    public static string Path => Built.Value;

    private const string Source = """
        using System; using System.IO;
        public static class P {
          public static int Main(string[] a) {
            string n = Path.GetFileNameWithoutExtension(AppDomain.CurrentDomain.FriendlyName).Replace(' ', '_');
            File.AppendAllText(Environment.GetEnvironmentVariable("ZENO_STUB_LOG"), n + " " + string.Join(" ", a) + Environment.NewLine);
            string rc = Environment.GetEnvironmentVariable("ZENO_STUB_RC_" + n);
            return rc == null ? 0 : int.Parse(rc);
          }
        }
        """;

    private static string Build()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "zeno-stub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = System.IO.Path.Combine(dir, "stub.cs");
        var exe = System.IO.Path.Combine(dir, "stub.exe");
        File.WriteAllText(src, Source);
        var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command",
                     $"Add-Type -TypeDefinition (Get-Content -Raw '{src}') -OutputType ConsoleApplication -OutputAssembly '{exe}'" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit(120_000);
        if (!File.Exists(exe)) throw new InvalidOperationException("Não foi possível compilar o executável substituto: " + err);
        return exe;
    }
}
