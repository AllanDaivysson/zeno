using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Zeno.Service.Protocol;

/// <summary>Sink que encaminha para a conexão atual (ou descarta eventos enquanto ninguém está conectado).</summary>
public sealed class SwitchableSink : IMessageSink
{
    private volatile JsonLineWriter? _current;

    public JsonLineWriter? Current
    {
        get => _current;
        set => _current = value;
    }

    public void Send(object message) => _current?.Send(message);
}

/// <summary>
/// Named pipes do Zeno. O DACL permite só o usuário dono, SYSTEM e Administradores. O monitor confere que o
/// cliente é o <c>zeno.exe</c> instalado ao lado do serviço; o auxiliar confere o PID que a interface informou.
/// </summary>
public static partial class PipeHost
{
    public static string MonitorPipeName(string userSid) => "Zeno.Monitor." + userSid;

    internal static PipeSecurity Security(SecurityIdentifier user, PipeAccessRights userRights)
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(user, userRights, AccessControlType.Allow));
        return ps;
    }

    private static SecurityIdentifier CurrentUser => WindowsIdentity.GetCurrent().User!;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    public static uint? ClientPid(NamedPipeServerStream server) =>
        GetNamedPipeClientProcessId(server.SafePipeHandle.DangerousGetHandle(), out var pid) ? pid : null;

    /// <summary>Caminho do executável de um processo (funciona para processos de integridade menor ou igual).</summary>
    public static string? ImagePath(uint pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Regra do monitor (testável): o cliente tem que ser o zeno.exe da mesma pasta do serviço.</summary>
    internal static bool IsTrustedUi(string? clientImage, string serviceDir) =>
        clientImage != null
        && string.Equals(Path.GetFullPath(clientImage), Path.GetFullPath(Path.Combine(serviceDir, "zeno.exe")), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Monitor: atende uma interface por vez, indefinidamente. Só a primeira instância do pipe é aceita
    /// (FirstPipeInstance): se outro processo já criou o nome, o monitor não sobe — ninguém se passa por ele.
    /// </summary>
    public static async Task RunMonitorAsync(Router router, SwitchableSink sink, string serviceDir, Func<string?, bool> trustClient, CancellationToken ct)
    {
        var name = MonitorPipeName(CurrentUser.Value);
        var security = Security(CurrentUser, PipeAccessRights.ReadWrite);
        bool first = true;
        while (!ct.IsCancellationRequested)
        {
            var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
            using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, options, 0, 0, security);
            first = false;
            await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            var pid = ClientPid(server);
            var image = pid is { } p ? ImagePath(p) : null;
            if (!trustClient(image))
            {
                Log.Warn("Monitor: conexão recusada de um processo que não é a interface do Zeno.");
                server.Disconnect();
                continue;
            }
            Log.Info("Monitor: interface conectada.");
            var writer = new JsonLineWriter(new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" }, background: true);
            sink.Current = writer;
            try
            {
                using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line == null) break;
                    _ = router.HandleLineAsync(line);
                }
            }
            catch (IOException)
            {
                // Interface fechou.
            }
            finally
            {
                sink.Current = null;
                writer.Flush(TimeSpan.FromSeconds(1));
                Log.Info("Monitor: interface desconectada.");
            }
        }
    }

    /// <summary>Auxiliar: cria o canal de saída e espera a interface (o PID informado) conectar.</summary>
    public static async Task<NamedPipeServerStream?> OpenOperationOutputAsync(string pipeName, uint expectedClientPid, TimeSpan timeout)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(pipeName, "^Zeno\\.Op\\.[0-9a-f]{32}$")) throw new ArgumentException("Nome de pipe inválido.");
        var server = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, Security(CurrentUser, PipeAccessRights.Read | PipeAccessRights.Synchronize));
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await server.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        if (ClientPid(server) != expectedClientPid)
        {
            Log.Warn("Auxiliar: o canal foi aberto por outro processo; resultado não será enviado por ele.");
            await server.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        return server;
    }
}
