using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Zeno.Service.Protocol;

/// <summary>Erro de domínio com código estável (para o app) e mensagem pt-BR legível.</summary>
public sealed class ServiceException : Exception
{
    public string Code { get; }

    public ServiceException(string code, string message, Exception? inner = null) : base(message, inner)
    {
        Code = code;
    }
}

/// <summary>Destino das mensagens do serviço (stdout em produção; memória nos testes).</summary>
public interface IMessageSink
{
    void Send(object message);

    void Emit(string evt, object? data) => Send(new EventMessage(evt, data));
}

public sealed record EventMessage(string Event, object? Data);

public sealed record ErrorBody(string Code, string Message);

/// <summary>
/// Escreve uma mensagem JSON por linha. A escrita é serializada por lock, então sensores, jogos,
/// drivers e respostas podem emitir de threads diferentes sem intercalar bytes.
/// </summary>
public sealed class JsonLineWriter : IMessageSink
{
    private readonly TextWriter _writer;
    private readonly object _lock = new();
    private bool _broken;

    public JsonLineWriter(TextWriter writer)
    {
        _writer = writer;
    }

    public static JsonLineWriter ForStdout()
    {
        var stream = Console.OpenStandardOutput();
        var w = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false, NewLine = "\n" };
        return new JsonLineWriter(w);
    }

    public void Send(object message)
    {
        string line;
        try
        {
            line = JsonSerializer.Serialize(message, message.GetType(), Json.Options);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao serializar mensagem", ex);
            return;
        }

        lock (_lock)
        {
            if (_broken) return;
            try
            {
                _writer.Write(line);
                _writer.Write('\n');
                _writer.Flush();
            }
            catch (IOException ex)
            {
                // O app fechou o pipe; não há para onde escrever.
                _broken = true;
                Log.Warn("stdout indisponível: " + ex.Message);
            }
        }
    }
}

/// <summary>Contexto passado a cada handler.</summary>
public sealed class RequestContext
{
    public RequestContext(JsonElement? @params, CancellationToken cancellation)
    {
        Params = @params;
        Cancellation = cancellation;
    }

    public JsonElement? Params { get; }
    public CancellationToken Cancellation { get; }

    public JsonElement RequireObject()
    {
        if (Params is { ValueKind: JsonValueKind.Object } p) return p;
        throw new ServiceException("invalid_params", "Parâmetros ausentes ou inválidos.");
    }

    public string? GetString(string name)
    {
        if (Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString();
        return null;
    }

    public int? GetInt(string name)
    {
        if (Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i))
            return i;
        return null;
    }

    public bool? GetBool(string name)
    {
        if (Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return null;
    }
}

public delegate Task<object?> Handler(RequestContext ctx);

/// <summary>
/// Roteia requisições JSON Lines para handlers. Cada requisição roda em sua própria Task:
/// um handler longo (ex.: drivers.scan) não bloqueia os demais.
/// </summary>
public sealed class Router
{
    private readonly Dictionary<string, Handler> _handlers = new(StringComparer.Ordinal);
    private readonly IMessageSink _sink;
    private readonly CancellationToken _shutdown;
    private int _inFlight;

    public Router(IMessageSink sink, CancellationToken shutdown = default)
    {
        _sink = sink;
        _shutdown = shutdown;
    }

    public int InFlight => Volatile.Read(ref _inFlight);

    public void Register(string method, Handler handler) => _handlers[method] = handler;

    public void Register(string method, Func<RequestContext, object?> handler) =>
        _handlers[method] = ctx => Task.FromResult(handler(ctx));

    public IReadOnlyCollection<string> Methods => _handlers.Keys;

    /// <summary>Processa uma linha recebida. Nunca lança exceção.</summary>
    public Task HandleLineAsync(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return Task.CompletedTask;

        JsonNode? id = null;
        string? method;
        JsonElement? prms = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                SendError(null, "invalid_request", "A mensagem deve ser um objeto JSON.");
                return Task.CompletedTask;
            }
            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                id = JsonNode.Parse(idEl.GetRawText());
            method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (root.TryGetProperty("params", out var p) && p.ValueKind != JsonValueKind.Null)
                prms = p.Clone();
        }
        catch (JsonException)
        {
            SendError(null, "parse_error", "Mensagem JSON inválida.");
            return Task.CompletedTask;
        }

        if (string.IsNullOrEmpty(method))
        {
            SendError(id, "invalid_request", "Campo \"method\" ausente.");
            return Task.CompletedTask;
        }

        if (!_handlers.TryGetValue(method, out var handler))
        {
            SendError(id, "method_not_found", $"Método desconhecido: {method}.");
            return Task.CompletedTask;
        }

        Interlocked.Increment(ref _inFlight);
        return Task.Run(async () =>
        {
            try
            {
                var result = await handler(new RequestContext(prms, _shutdown)).ConfigureAwait(false);
                _sink.Send(new ResultMessage(id, result ?? new { ok = true }));
            }
            catch (ServiceException ex)
            {
                Log.Warn($"{method}: {ex.Code}: {ex.Message}");
                SendError(id, ex.Code, ex.Message);
            }
            catch (OperationCanceledException)
            {
                SendError(id, "cancelled", "Operação cancelada porque o serviço está sendo encerrado.");
            }
            catch (Exception ex)
            {
                Log.Error($"Erro no handler {method}", ex);
                SendError(id, "internal_error", "Erro interno no serviço: " + ex.Message);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        });
    }

    private void SendError(JsonNode? id, string code, string message) =>
        _sink.Send(new ErrorMessage(id, new ErrorBody(code, message)));

    private sealed record ResultMessage(JsonNode? Id, object Result);

    private sealed record ErrorMessage(JsonNode? Id, ErrorBody Error);
}
