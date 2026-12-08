using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Zeno.Service.Data;
using Zeno.Service.Protocol;

namespace Zeno.Service.Optimize;

public sealed record SpeedTestResult(
    string Time,
    double? DownloadMbps,
    double? UploadMbps,
    double? LatencyMs,
    double? JitterMs,
    string Server,
    double DownloadedMb,
    double UploadedMb,
    string? Error);

/// <summary>
/// Teste de velocidade pela rede da Cloudflare (mesmos endpoints do speed.cloudflare.com):
/// latência com requisições vazias, depois download e upload com várias conexões em paralelo
/// por ~10 s cada. Os 2 primeiros segundos de cada fase são aquecimento e não entram na média.
/// Progresso no evento "net.speed".
/// </summary>
public sealed class SpeedTest
{
    private const string Base = "https://speed.cloudflare.com";
    private const string HistoryKey = "speedtest:history";
    private static readonly TimeSpan Phase = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Warmup = TimeSpan.FromSeconds(2);
    /// <summary>Teto de dados por fase, para conexões muito rápidas não gastarem demais.</summary>
    private const long MaxPhaseBytes = 1_500_000_000;

    private static readonly HttpClient Client = CreateClient();
    private readonly IMessageSink _sink;
    private readonly Database _db;
    private readonly SemaphoreSlim _running = new(1, 1);

    public SpeedTest(IMessageSink sink, Database db)
    {
        _sink = sink;
        _db = db;
    }

    private static HttpClient CreateClient()
    {
        var h = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Zeno/" + ServiceHost.Version);
        return h;
    }

    private void Emit(string phase, double percent, double? mbps, string message) =>
        _sink.Emit("net.speed", new { phase, percent = Math.Round(Math.Clamp(percent, 0, 100)), mbps = mbps is { } m ? Math.Round(m, 1) : (double?)null, message });

    public List<SpeedTestResult> History()
    {
        try
        {
            var json = _db.GetValue(HistoryKey);
            return json == null ? new() : JsonSerializer.Deserialize<List<SpeedTestResult>>(json, Json.Options) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public async Task<SpeedTestResult> RunAsync(CancellationToken ct)
    {
        if (!await _running.WaitAsync(0, ct).ConfigureAwait(false))
            throw new ServiceException("busy", "Já existe um teste de velocidade em andamento.");
        try
        {
            Emit("latency", 0, null, "Conectando ao servidor de teste…");
            var server = await ServerNameAsync(ct).ConfigureAwait(false);
            var (lat, jit) = await LatencyAsync(ct).ConfigureAwait(false);
            Emit("download", 10, null, "Medindo o download…");
            var (down, downBytes) = await MeasureAsync(download: true, ct).ConfigureAwait(false);
            Emit("upload", 55, null, "Medindo o upload…");
            var (up, upBytes) = await MeasureAsync(download: false, ct).ConfigureAwait(false);
            var result = new SpeedTestResult(Iso.Utc(DateTime.UtcNow), Round(down), Round(up), Round(lat), Round(jit), server,
                Math.Round(downBytes / 1e6, 1), Math.Round(upBytes / 1e6, 1), null);
            Save(result);
            Emit("done", 100, null, "Teste concluído.");
            return result;
        }
        catch (HttpRequestException ex)
        {
            Emit("done", 100, null, "Falhou.");
            throw new ServiceException("network_error", "Não foi possível falar com o servidor de teste (speed.cloudflare.com): " + ex.Message);
        }
        finally
        {
            _running.Release();
        }
    }

    private static double? Round(double? v) => v is { } x && double.IsFinite(x) ? Math.Round(x, 1) : null;

    private void Save(SpeedTestResult r)
    {
        var list = History();
        list.Insert(0, r);
        _db.SetValue(HistoryKey, JsonSerializer.Serialize(list.Take(20).ToList(), Json.Options));
    }

    /// <summary>"Cloudflare GRU (São Paulo)" a partir de /cdn-cgi/trace.</summary>
    private static async Task<string> ServerNameAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var text = await Client.GetStringAsync(Base + "/cdn-cgi/trace", cts.Token).ConfigureAwait(false);
            var colo = text.Split('\n').FirstOrDefault(l => l.StartsWith("colo="))?[5..].Trim();
            return colo == null ? "Cloudflare" : $"Cloudflare {colo}{(Cities.TryGetValue(colo, out var c) ? $" ({c})" : "")}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return "Cloudflare";
        }
    }

    private static readonly Dictionary<string, string> Cities = new()
    {
        ["GRU"] = "São Paulo", ["GIG"] = "Rio de Janeiro", ["CNF"] = "Belo Horizonte", ["BSB"] = "Brasília", ["POA"] = "Porto Alegre",
        ["CWB"] = "Curitiba", ["FOR"] = "Fortaleza", ["REC"] = "Recife", ["SSA"] = "Salvador", ["VCP"] = "Campinas", ["FLN"] = "Florianópolis",
        ["MIA"] = "Miami", ["EZE"] = "Buenos Aires", ["SCL"] = "Santiago",
    };

    private static async Task<(double? Median, double? Jitter)> LatencyAsync(CancellationToken ct)
    {
        var samples = new List<double>();
        for (int i = 0; i < 21; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                using var resp = await Client.GetAsync(Base + "/__down?bytes=0", HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                sw.Stop();
                // A primeira requisição inclui DNS + TLS: fica de fora. O tempo de processamento
                // no servidor (Server-Timing) é descontado, como no speed.cloudflare.com.
                if (i > 0 && resp.IsSuccessStatusCode)
                    samples.Add(Math.Max(0.1, sw.Elapsed.TotalMilliseconds - ServerMs(resp)));
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }
        if (samples.Count == 0) return (null, null);
        var sorted = samples.OrderBy(x => x).ToList();
        double median = sorted[sorted.Count / 2];
        double jitter = samples.Count > 1 ? samples.Zip(samples.Skip(1), (a, b) => Math.Abs(a - b)).Average() : 0;
        return (median, jitter);
    }

    /// <summary>Soma dos "dur" do cabeçalho Server-Timing (ms gastos dentro da Cloudflare).</summary>
    private static double ServerMs(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Server-Timing", out var values)) return 0;
        double sum = 0;
        foreach (var part in string.Join(",", values).Split(','))
        {
            var i = part.IndexOf("dur=", StringComparison.Ordinal);
            if (i < 0) continue;
            var num = new string(part[(i + 4)..].TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
            if (double.TryParse(num, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) sum += d;
        }
        return sum;
    }

    /// <summary>Uma fase (download ou upload). Retorna Mbps médio depois do aquecimento e o total transferido.</summary>
    private async Task<(double? Mbps, long Bytes)> MeasureAsync(bool download, CancellationToken ct)
    {
        long total = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sw = Stopwatch.StartNew();
        int workers = download ? 6 : 4;

        async Task Worker()
        {
            var buffer = new byte[64 * 1024];
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    if (download)
                    {
                        using var resp = await Client.GetAsync(Base + "/__down?bytes=50000000", HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                        resp.EnsureSuccessStatusCode();
                        await using var s = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                        int n;
                        while ((n = await s.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                            if (Interlocked.Add(ref total, n) > MaxPhaseBytes) cts.Cancel();
                    }
                    else
                    {
                        using var content = new CountingContent(10_000_000, n =>
                        {
                            if (Interlocked.Add(ref total, n) > MaxPhaseBytes) cts.Cancel();
                        });
                        using var resp = await Client.PostAsync(Base + "/__up", content, cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return;
                }
                catch (IOException) when (cts.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(Worker, CancellationToken.None)).ToList();
        long warmBytes = 0;
        bool warmed = false;
        long lastBytes = 0;
        var lastT = TimeSpan.Zero;
        try
        {
            while (sw.Elapsed < Phase && !cts.IsCancellationRequested)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                var now = sw.Elapsed;
                var bytes = Interlocked.Read(ref total);
                if (!warmed && now >= Warmup)
                {
                    warmed = true;
                    warmBytes = bytes;
                }
                double instant = (bytes - lastBytes) * 8 / 1e6 / Math.Max(0.001, (now - lastT).TotalSeconds);
                lastBytes = bytes;
                lastT = now;
                double frac = Math.Min(1, now / Phase);
                Emit(download ? "download" : "upload", download ? 10 + frac * 45 : 55 + frac * 45, instant,
                    download ? "Medindo o download…" : "Medindo o upload…");
            }
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            sw.Stop();
        }
        ct.ThrowIfCancellationRequested();
        var end = Math.Min(sw.Elapsed.TotalSeconds, Phase.TotalSeconds);
        var final = Interlocked.Read(ref total);
        if (!warmed)
        {
            // Teto de dados atingido antes do fim do aquecimento: usa a fase toda.
            return final > 0 ? (final * 8 / 1e6 / Math.Max(0.5, sw.Elapsed.TotalSeconds), final) : (null, 0);
        }
        double secs = Math.Max(0.5, end - Warmup.TotalSeconds);
        return ((final - warmBytes) * 8 / 1e6 / secs, final);
    }

    /// <summary>Corpo de upload gerado na hora (zeros), contando os bytes à medida que são enviados.</summary>
    private sealed class CountingContent : HttpContent
    {
        private readonly long _length;
        private readonly Action<int> _onWrite;

        public CountingContent(long length, Action<int> onWrite)
        {
            _length = length;
            _onWrite = onWrite;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            var chunk = new byte[64 * 1024];
            long left = _length;
            while (left > 0)
            {
                int n = (int)Math.Min(chunk.Length, left);
                await stream.WriteAsync(chunk.AsMemory(0, n), ct).ConfigureAwait(false);
                _onWrite(n);
                left -= n;
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}
