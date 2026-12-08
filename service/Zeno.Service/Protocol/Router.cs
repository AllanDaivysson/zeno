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
/// No modo em segundo plano (stdout de produção), Send só enfileira: uma thread dedicada escreve no pipe, de modo
/// que um app lento para ler o stdout não trava o loop de sensores nem os handlers. Se a fila de eventos encher,
/// eventos novos são descartados (respostas nunca são descartadas).
/// </summary>
public sealed class JsonLineWriter : IMessageSink, IDisposable
{
    public const int MaxQueuedEvents = 512;

    private readonly TextWriter _writer;
    private readonly object _lock = new();
    private readonly Queue<(string Line, bool IsEvent)>? _queue;
    private readonly Thread? _thread;
    private int _queuedEvents;
    private long _dropped;
    private bool _completed;
    private volatile bool _broken;

    public JsonLineWriter(TextWriter writer, bool background = false)
    {
        _writer = writer;
        if (background)
        {
            _queue = new Queue<(string, bool)>();
            _thread = new Thread(WriteLoop) { IsBackground = true, Name = "Zeno.Stdout" };
            _thread.Start();
        }
    }

    public static JsonLineWriter ForStdout()
    {
        var stream = Console.OpenStandardOutput();
        var w = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false, NewLine = "\n" };
        return new JsonLineWriter(w, background: true);
    }

    /// <summary>Eventos descartados porque o app não estava lendo o stdout.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public void Send(object message)
    {
        if (_broken) return;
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

        if (_queue == null)
        {
            lock (_lock) WriteLine(line);
            return;
        }

        bool isEvent = message is EventMessage;
        lock (_lock)
        {
            if (_completed) return;
            if (isEvent)
            {
                if (_queuedEvents >= MaxQueuedEvents)
                {
                    if (Interlocked.Increment(ref _dropped) % 100 == 1)
                        Log.Warn($"stdout lento: {Dropped} evento(s) descartado(s).");
                    return;
                }
                _queuedEvents++;
            }
            _queue.Enqueue((line, isEvent));
            Monitor.Pulse(_lock);
        }
    }

    private void WriteLoop()
    {
        while (true)
        {
            (string Line, bool IsEvent) item;
            lock (_lock)
            {
                while (_queue!.Count == 0)
                {
                    if (_completed) return;
                    Monitor.Wait(_lock);
                }
                item = _queue.Dequeue();
                if (item.IsEvent) _queuedEvents--;
            }
            // Fora do lock: um pipe cheio bloqueia só esta thread.
            WriteLine(item.Line);
            if (_broken)
            {
                lock (_lock)
                {
                    _queue!.Clear();
                    _queuedEvents = 0;
                    _completed = true;
                }
                return;
            }
        }
    }

    private void WriteLine(string line)
    {
        if (_broken) return;
        try
        {
            _writer.Write(line);
            _writer.Write('\n');
            _writer.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // O app fechou o pipe; não há para onde escrever.
            _broken = true;
            Log.Warn("stdout indisponível: " + ex.Message);
        }
    }

    /// <summary>Escreve o que estiver na fila (até <paramref name="timeout"/>) e encerra a thread de escrita.</summary>
    public void Flush(TimeSpan timeout)
    {
        if (_thread == null) return;
        lock (_lock)
        {
            _completed = true;
            Monitor.PulseAll(_lock);
        }
        _thread.Join(timeout);
    }

    public void Dispose() => Flush(TimeSpan.FromSeconds(2));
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

    public Router(IMessageSink sink, CancellationToken shutdown = default, ServiceMode mode = ServiceMode.Full)
    {
        _sink = sink;
        _shutdown = shutdown;
        Mode = mode;
    }

    /// <summary>Modo do processo: decide quais métodos podem rodar aqui (<see cref="MethodPolicy"/>).</summary>
    public ServiceMode Mode { get; }

    public int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>Registra o handler. Métodos de <see cref="Consent"/> passam SEMPRE pela checagem de consentimento.</summary>
    public void Register(string method, Handler handler) => _handlers[method] = Consent.Guard(method, handler);

    public void Register(string method, Func<RequestContext, object?> handler) =>
        Register(method, (Handler)(ctx => Task.FromResult(handler(ctx))));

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

        if (!MethodPolicy.IsAllowed(Mode, method))
        {
            SendError(id, Mode == ServiceMode.Monitor ? "privileged_required" : "not_allowed_here",
                Mode == ServiceMode.Monitor
                    ? "Esta operação altera o Windows e precisa da confirmação do administrador (UAC). Ela não pode ser feita pelo monitor."
                    : "Este processo só executa operações de administrador confirmadas.");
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
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                SendError(id, "cancelled", "Operação cancelada porque o serviço está sendo encerrado.");
            }
            catch (OperationCanceledException ex)
            {
                // Tempo limite interno (ex.: HttpClient), não encerramento do serviço.
                Log.Warn($"{method}: operação expirou: {ex.Message}");
                SendError(id, "timeout", "A operação demorou demais e foi interrompida. Tente novamente.");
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
