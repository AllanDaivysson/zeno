using System.Globalization;
using System.Text;
using System.Text.Json;
using Zeno.Service.Protocol;

namespace Zeno.Service;

/// <summary>
/// Auxiliar elevado de UMA operação:
/// <c>zeno-service.exe --mode op --request &lt;base64url do JSON&gt; --out-pipe Zeno.Op.&lt;hex&gt; --client-pid &lt;pid&gt;</c>.
/// A interface o abre com UAC. Ele valida a requisição, mostra a confirmação nativa e executa só se a pessoa clicar Sim.
/// A saída (eventos de progresso + resposta) vai pelo pipe para a interface.
/// </summary>
public static class OperationMode
{
    public sealed record Request(string Line, JsonElement? Id, string Method, JsonElement? Params);

    /// <summary>Lê e valida os argumentos (testável). Lança ArgumentException se algo estiver errado.</summary>
    public static (Request Req, string Pipe, uint ClientPid) ParseArgs(string[] args)
    {
        string Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : throw new ArgumentException("Argumento ausente: " + name);
        }
        var b64 = Arg("--request");
        if (b64.Length > 24_000) throw new ArgumentException("Requisição grande demais.");
        string json;
        try
        {
            var padded = b64.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            json = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            throw new ArgumentException("Requisição inválida.");
        }
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(json).RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new ArgumentException("Requisição inválida.");
        }
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String)
            throw new ArgumentException("Requisição sem método.");
        var method = m.GetString()!;
        if (!MethodPolicy.Privileged.Contains(method)) throw new ArgumentException("Método não permitido no auxiliar: " + method);
        JsonElement? id = root.TryGetProperty("id", out var idEl) ? idEl : null;
        JsonElement? prms = root.TryGetProperty("params", out var p) && p.ValueKind != JsonValueKind.Null ? p : null;
        var pipe = Arg("--out-pipe");
        if (!uint.TryParse(Arg("--client-pid"), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == 0)
            throw new ArgumentException("PID inválido.");
        return (new Request(json, id, method, prms), pipe, pid);
    }

    public static async Task<int> RunAsync(string[] args, string dataDir, string? presentMon)
    {
        if (!Native.IsAdministrator())
        {
            Log.Warn("Auxiliar iniciado sem elevação; nada foi feito.");
            return 3;
        }
        Request req;
        string pipe;
        uint clientPid;
        try
        {
            (req, pipe, clientPid) = ParseArgs(args);
        }
        catch (ArgumentException ex)
        {
            Log.Warn("Auxiliar: " + ex.Message);
            return 2;
        }

        var sink = new SwitchableSink();
        await using var output = await PipeHost.OpenOperationOutputAsync(pipe, clientPid, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        JsonLineWriter? writer = null;
        if (output != null)
        {
            writer = new JsonLineWriter(new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" });
            sink.Current = writer;
        }
        else
        {
            // Sem a interface conectada não há quem acompanhe: não executa nada.
            Log.Warn("Auxiliar: a interface não se conectou; operação não executada.");
            return 4;
        }

        using var host = new ServiceHost(sink, dataDir, presentMon, ServiceMode.Operation);
        var text = host.DescribeOperation(req.Method, req.Params);
        if (!OperationPrompt.Confirm(text))
        {
            Log.Info($"Auxiliar: {req.Method} recusado na confirmação do Windows.");
            sink.Send(new Dictionary<string, object?>
            {
                ["id"] = req.Id,
                ["error"] = new ErrorBody("consent_denied", "Operação cancelada na confirmação do Windows. Nada foi alterado."),
            });
        }
        else
        {
            Log.Info($"Auxiliar: {req.Method} confirmado; executando.");
            await host.Router.HandleLineAsync(req.Line).ConfigureAwait(false);
        }
        writer.Flush(TimeSpan.FromSeconds(2));
        return 0;
    }
}
