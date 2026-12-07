using System.Collections.Concurrent;
using System.Text.Json;
using Zeno.Service.Protocol;

namespace Zeno.Service.Tests;

public class ProtocolTests
{
    /// <summary>Sink em memória que serializa como o stdout faria (uma linha JSON por mensagem).</summary>
    private sealed class MemorySink : IMessageSink
    {
        public readonly ConcurrentQueue<string> Lines = new();
        private readonly StringWriter _sw = new();
        private readonly JsonLineWriter _writer;

        public MemorySink()
        {
            _writer = new JsonLineWriter(_sw);
        }

        public void Send(object message)
        {
            _writer.Send(message);
            Lines.Enqueue(JsonSerializer.Serialize(message, message.GetType(), Json.Options));
        }

        public string Raw => _sw.ToString();

        public JsonElement Single()
        {
            Assert.Single(Lines);
            Lines.TryPeek(out var l);
            return JsonDocument.Parse(l!).RootElement;
        }
    }

    private static (Router Router, MemorySink Sink) Create()
    {
        var sink = new MemorySink();
        var r = new Router(sink);
        r.Register("app.ping", _ => new { version = "9.9.9" });
        r.Register("echo", ctx => new { value = ctx.GetString("value"), n = ctx.GetInt("n"), b = ctx.GetBool("b") });
        r.Register("fail.domain", _ => throw new ServiceException("ai_not_configured", "Configure a chave."));
        r.Register("fail.bug", _ => throw new InvalidOperationException("boom"));
        r.Register("async.null", async _ =>
        {
            await Task.Yield();
            return null;
        });
        return (r, sink);
    }

    [Fact]
    public async Task RoutesRequestAndEchoesNumericId()
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("{\"id\":1,\"method\":\"app.ping\"}");
        var msg = sink.Single();
        Assert.Equal(1, msg.GetProperty("id").GetInt32());
        Assert.Equal("9.9.9", msg.GetProperty("result").GetProperty("version").GetString());
        Assert.False(msg.TryGetProperty("error", out _));
    }

    [Theory]
    [InlineData("1000000000")]
    [InlineData("9007199254740991")]
    [InlineData("9223372036854775807")]
    public async Task EchoesLargeInt64IdsExactly(string id)
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("{\"id\":" + id + ",\"method\":\"app.ping\"}");
        Assert.Single(sink.Lines);
        Assert.StartsWith("{\"id\":" + id + ",\"result\":", sink.Lines.First());
        Assert.Equal(long.Parse(id), sink.Single().GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task EchoesStringIdAndPassesParams()
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("{\"id\":\"abc\",\"method\":\"echo\",\"params\":{\"value\":\"olá\",\"n\":7,\"b\":true}}");
        var msg = sink.Single();
        Assert.Equal("abc", msg.GetProperty("id").GetString());
        var res = msg.GetProperty("result");
        Assert.Equal("olá", res.GetProperty("value").GetString());
        Assert.Equal(7, res.GetProperty("n").GetInt32());
        Assert.True(res.GetProperty("b").GetBoolean());
    }

    [Fact]
    public async Task UnknownMethodReturnsMethodNotFound()
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("{\"id\":5,\"method\":\"nao.existe\"}");
        var err = sink.Single().GetProperty("error");
        Assert.Equal("method_not_found", err.GetProperty("code").GetString());
        Assert.Contains("nao.existe", err.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("isto não é json")]
    [InlineData("{\"id\":1,")]
    public async Task InvalidJsonReturnsParseError(string line)
    {
        var (r, sink) = Create();
        await r.HandleLineAsync(line);
        var msg = sink.Single();
        Assert.Equal(JsonValueKind.Null, msg.GetProperty("id").ValueKind);
        Assert.Equal("parse_error", msg.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task MissingMethodIsInvalidRequest()
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("{\"id\":3}");
        Assert.Equal("invalid_request", sink.Single().GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task BlankLinesAreIgnored()
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("   ");
        Assert.Empty(sink.Lines);
    }

    [Fact]
    public async Task ServiceExceptionMapsToItsCode()
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("{\"id\":2,\"method\":\"fail.domain\"}");
        var msg = sink.Single();
        Assert.Equal(2, msg.GetProperty("id").GetInt32());
        Assert.Equal("ai_not_configured", msg.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("Configure a chave.", msg.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task UnexpectedExceptionBecomesInternalErrorWithoutCrashing()
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("{\"id\":4,\"method\":\"fail.bug\"}");
        await r.HandleLineAsync("{\"id\":5,\"method\":\"app.ping\"}");
        var lines = sink.Lines.Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("internal_error", lines.First(l => l.GetProperty("id").GetInt32() == 4).GetProperty("error").GetProperty("code").GetString());
        Assert.True(lines.First(l => l.GetProperty("id").GetInt32() == 5).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task NullResultBecomesOk()
    {
        var (r, sink) = Create();
        await r.HandleLineAsync("{\"id\":9,\"method\":\"async.null\"}");
        Assert.True(sink.Single().GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task LongHandlerDoesNotBlockOtherRequests()
    {
        var sink = new MemorySink();
        var r = new Router(sink);
        var release = new TaskCompletionSource();
        r.Register("slow", async _ =>
        {
            await release.Task;
            return new { done = true };
        });
        r.Register("fast", _ => new { done = true });

        var slow = r.HandleLineAsync("{\"id\":1,\"method\":\"slow\"}");
        await r.HandleLineAsync("{\"id\":2,\"method\":\"fast\"}");
        Assert.False(slow.IsCompleted);
        Assert.Single(sink.Lines);
        Assert.Equal(2, JsonDocument.Parse(sink.Lines.First()).RootElement.GetProperty("id").GetInt32());
        Assert.Equal(1, r.InFlight);

        release.SetResult();
        await slow;
        Assert.Equal(2, sink.Lines.Count);
        Assert.Equal(0, r.InFlight);
    }

    [Fact]
    public void EventsAndCamelCaseSerialization()
    {
        var sink = new MemorySink();
        ((IMessageSink)sink).Emit("drivers.progress", new DriversProgress("windows_update", 42.5, "Consultando..."));
        var msg = sink.Single();
        Assert.Equal("drivers.progress", msg.GetProperty("event").GetString());
        Assert.Equal(42.5, msg.GetProperty("data").GetProperty("percent").GetDouble());
        Assert.False(msg.TryGetProperty("id", out _));
        // Uma mensagem por linha, terminada em \n.
        Assert.EndsWith("\n", sink.Raw);
        Assert.Single(sink.Raw.TrimEnd('\n').Split('\n'));
    }

    [Fact]
    public void NullableNumbersAreEmittedAndOptionalFieldsOmitted()
    {
        var frame = new SensorFrame("2026-01-01T00:00:00.000Z",
            new CpuSensors(10, null, null, null, new double[] { 1, 2 }),
            null,
            new RamSensors(1000, 2000, 50, null),
            Array.Empty<DiskSensors>(),
            new NetSensors(0, 0),
            true,
            null);
        var json = JsonDocument.Parse(Json.Serialize(frame)).RootElement;
        Assert.Equal(JsonValueKind.Null, json.GetProperty("cpu").GetProperty("tempC").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("gpu").ValueKind);
        Assert.False(json.TryGetProperty("sensorsHint", out _));
        Assert.True(json.GetProperty("sensorsAvailable").GetBoolean());
    }

    [Fact]
    public void ConcurrentWritesProduceWholeLines()
    {
        var sw = new StringWriter();
        var w = new JsonLineWriter(sw);
        Parallel.For(0, 200, i => w.Send(new EventMessage("sensors", new { i, text = new string('x', 500) })));
        var lines = sw.ToString().TrimEnd('\n').Split('\n');
        Assert.Equal(200, lines.Length);
        foreach (var l in lines) JsonDocument.Parse(l).Dispose();
    }
    /// <summary>TextWriter que bloqueia cada escrita até ser liberado (simula o app sem ler o stdout).</summary>
    private sealed class BlockingWriter : TextWriter
    {
        public readonly ManualResetEventSlim Gate = new(false);
        public readonly StringWriter Inner = new();
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void Write(char value)
        {
            Gate.Wait();
            lock (Inner) Inner.Write(value);
        }

        public override void Write(string? value)
        {
            Gate.Wait();
            lock (Inner) Inner.Write(value);
        }
    }

    [Fact]
    public void SlowStdoutDoesNotBlockSendersAndKeepsResponses()
    {
        var bw = new BlockingWriter();
        var w = new JsonLineWriter(bw, background: true);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < JsonLineWriter.MaxQueuedEvents + 100; i++) w.Send(new EventMessage("sensors", new { i }));
        w.Send(new { id = 1, result = new { ok = true } });
        Assert.True(sw.ElapsedMilliseconds < 2000, "Send bloqueou com o stdout parado");
        Assert.True(w.Dropped > 0);

        bw.Gate.Set();
        w.Flush(TimeSpan.FromSeconds(5));
        string text;
        lock (bw.Inner) text = bw.Inner.ToString();
        var lines = text.TrimEnd('\n').Split('\n');
        foreach (var l in lines) JsonDocument.Parse(l).Dispose();
        // A resposta nunca é descartada, e a ordem é preservada.
        Assert.Contains("\"id\":1", lines[^1]);
        Assert.Contains("\"i\":0", lines[0]);
    }

    [Fact]
    public async Task InternalTimeoutIsNotReportedAsShutdown()
    {
        var sink = new MemorySink();
        var r = new Router(sink);
        r.Register("timeout", _ => throw new TaskCanceledException("HttpClient.Timeout"));
        await r.HandleLineAsync("{\"id\":1,\"method\":\"timeout\"}");
        Assert.Equal("timeout", sink.Single().GetProperty("error").GetProperty("code").GetString());

        using var cts = new CancellationTokenSource();
        var sink2 = new MemorySink();
        var r2 = new Router(sink2, cts.Token);
        r2.Register("wait", async ctx =>
        {
            await Task.Delay(Timeout.Infinite, ctx.Cancellation);
            return null;
        });
        var t = r2.HandleLineAsync("{\"id\":2,\"method\":\"wait\"}");
        cts.Cancel();
        await t;
        Assert.Equal("cancelled", sink2.Single().GetProperty("error").GetProperty("code").GetString());
    }
}
