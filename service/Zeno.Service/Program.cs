using System.Text;
using Zeno.Service;
using Zeno.Service.Data;
using Zeno.Service.Games;
using Zeno.Service.Hardware;
using Zeno.Service.Protocol;

// Zeno.Service — sidecar do app Zeno. Protocolo: JSON Lines em stdin/stdout; log em stderr e %LOCALAPPDATA%\Zeno\logs.

if (args.Contains(GpuSensorProcess.HostArg))
{
    return GpuSensorProcess.RunHost();
}

if (args.Contains("--dump-sensors"))
{
    Console.OutputEncoding = Encoding.UTF8;
    Console.WriteLine(SensorService.DumpSensors());
    return 0;
}

// Páginas de código OEM (saída de chkdsk/dism/netsh).
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

// stderr em UTF-8 (o app lê o log como UTF-8; o padrão seria a página de código OEM).
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

var dataDir = AppPaths.DataDir();
Log.Init(Path.Combine(dataDir, "logs"));

// O stdout é exclusivo do protocolo: qualquer Console.Write de bibliotecas vai para o stderr.
var protocolOut = JsonLineWriter.ForStdout();
Console.SetOut(Console.Error);

AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Exceção não tratada", e.ExceptionObject as Exception);
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    Log.Error("Exceção de Task não observada", e.Exception);
    e.SetObserved();
};

var presentMon = GameCaptureService.ResolvePresentMon(args);
Log.Info($"Zeno.Service {ServiceHost.Version} iniciando (admin: {Native.IsAdministrator()}, dados: {dataDir}, PresentMon: {presentMon ?? "não encontrado"})");

var host = new ServiceHost(protocolOut, dataDir, presentMon);
host.Start();

using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
var pending = new List<Task>();
while (true)
{
    string? line;
    try
    {
        line = await stdin.ReadLineAsync().ConfigureAwait(false);
    }
    catch (IOException ex)
    {
        Log.Warn("stdin falhou: " + ex.Message);
        break;
    }
    if (line == null) break;
    var t = host.Router.HandleLineAsync(line);
    if (!t.IsCompleted)
    {
        pending.RemoveAll(p => p.IsCompleted);
        pending.Add(t);
    }
}

Log.Info("stdin fechado; encerrando.");
// Dá um instante para respostas curtas em andamento saírem antes de encerrar.
await Task.WhenAny(Task.WhenAll(pending), Task.Delay(1500)).ConfigureAwait(false);
host.Dispose();
// Escreve as últimas mensagens enfileiradas antes de sair.
protocolOut.Flush(TimeSpan.FromSeconds(1));
return 0;
