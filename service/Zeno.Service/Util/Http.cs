using System.Net;
using Zeno.Service.Protocol;

namespace Zeno.Service.Util;

/// <summary>HttpClient compartilhado e download com progresso.</summary>
public static class Http
{
    public static readonly HttpClient Client = Create();

    private static HttpClient Create()
    {
        var h = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        { Timeout = TimeSpan.FromSeconds(30) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Zeno/" + ServiceHost.Version);
        return h;
    }

    public static async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await Client.GetAsync(url, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    /// <summary>Baixa para <paramref name="dest"/> (via .part). <paramref name="progress"/> recebe 0..1 (ou -1 sem tamanho).</summary>
    public static async Task DownloadAsync(string url, string dest, Action<double, long> progress, CancellationToken ct, string? referer = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var part = dest + ".part";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (referer != null) req.Headers.Referrer = new Uri(referer);
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new ServiceException("download_failed", $"Download falhou (HTTP {(int)resp.StatusCode}).");
        long? total = resp.Content.Headers.ContentLength;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = File.Create(part))
        {
            var buf = new byte[1 << 16];
            long done = 0;
            var last = DateTime.MinValue;
            int n;
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(TimeSpan.FromSeconds(60)); // conexão parada
                n = await src.ReadAsync(buf, idle.Token).ConfigureAwait(false);
                if (n <= 0) break;
                await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
                if (DateTime.UtcNow - last > TimeSpan.FromMilliseconds(400))
                {
                    last = DateTime.UtcNow;
                    progress(total is > 0 ? done / (double)total.Value : -1, done);
                }
            }
            if (total is > 0 && done != total)
                throw new ServiceException("download_failed", "Download incompleto (a conexão caiu). Tente novamente.");
        }
        File.Move(part, dest, overwrite: true);
    }
}
