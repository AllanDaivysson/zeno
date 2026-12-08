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

// Instalador/desinstalador (NSIS, elevado): tarefa do monitor.
if (args.Contains("--install-task") || args.Contains("--uninstall-task"))
{
    Log.Init(Path.Combine(AppPaths.DataDir(), "logs"), stderr: false);
    try
    {
        if (args.Contains("--install-task")) Zeno.Service.SystemOps.MonitorTask.Install(AppContext.BaseDirectory);
        else
        {
            Log.Info($"Tarefas do monitor removidas: {Zeno.Service.SystemOps.MonitorTask.UninstallAll()}.");
            // Desinstalação com limpeza de driver agendada: desfaz Modo Seguro, RunOnce e a política do Windows Update.
            var dir = AppPaths.DataDir();
            var gpu = new Zeno.Service.Gpu.GpuDriverService(new SwitchableSink(), new Zeno.Service.Data.ActionLog(Path.Combine(dir, "zeno.db"), dir), dir);
            var cancel = gpu.DduCancelAsync("uninstall", CancellationToken.None).GetAwaiter().GetResult();
            Log.Info("Desinstalação: " + cancel.Message);
        }
        return 0;
    }
    catch (Exception ex)
    {
        Log.Error("Tarefa do monitor", ex);
        return 1;
    }
}

ServiceMode mode;
try
{
    mode = MethodPolicy.Parse(args);
}
catch (ArgumentException)
{
    return 2;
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
Log.Info($"Zeno.Service {ServiceHost.Version} iniciando (modo: {mode}, admin: {Native.IsAdministrator()}, dados: {dataDir}, PresentMon: {presentMon ?? "não encontrado"})");

if (mode == ServiceMode.Operation)
{
    protocolOut.Dispose();
    return await OperationMode.RunAsync(args, dataDir, presentMon).ConfigureAwait(false);
}

if (mode == ServiceMode.Monitor && args.Contains("--pipe"))
{
    protocolOut.Dispose();
    var pipeSink = new SwitchableSink();
    var monitorHost = new ServiceHost(pipeSink, dataDir, presentMon, ServiceMode.Monitor);
    monitorHost.Start();
    try
    {
        await PipeHost.RunMonitorAsync(monitorHost.Router, pipeSink, AppContext.BaseDirectory,
            image => PipeHost.IsTrustedUi(image, AppContext.BaseDirectory), CancellationToken.None).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        // Outro processo já tem o nome do pipe (outro monitor, ou alguém tentando se passar por ele).
        Log.Warn("Monitor não iniciado: o pipe já existe. " + ex.GetType().Name);
    }
    monitorHost.Dispose();
    return 0;
}

var host = new ServiceHost(protocolOut, dataDir, presentMon, mode);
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
