using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Zeno.Service.Data;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.Optimize;

public sealed record PingResult(string Target, string Name, string Method, double? AvgMs, double? MinMs, double? MaxMs, double? JitterMs, double? LossPct, int Samples, string? Error);

public sealed record DnsCurrent(string? Adapter, IReadOnlyList<string> Servers, string? Provider);

public sealed record DnsBenchmarkEntry(string Provider, string Name, IReadOnlyList<string> Servers, double? AvgMs, int Failures);

public sealed record DnsBenchmark(DnsCurrent? Current, IReadOnlyList<DnsBenchmarkEntry> Results);

/// <summary>Rede para jogos: latência/jitter/perda, benchmark e troca de DNS (com o valor anterior guardado).</summary>
public sealed partial class NetService
{
    public const int Samples = 20;

    internal sealed record Provider(string Id, string Name, string[] V4, string[] V6);

    internal static readonly Provider[] Providers =
    {
        new("cloudflare", "Cloudflare", new[] { "1.1.1.1", "1.0.0.1" }, new[] { "2606:4700:4700::1111", "2606:4700:4700::1001" }),
        new("google", "Google", new[] { "8.8.8.8", "8.8.4.4" }, new[] { "2001:4860:4860::8888", "2001:4860:4860::8844" }),
        new("quad9", "Quad9", new[] { "9.9.9.9", "149.112.112.112" }, new[] { "2620:fe::fe", "2620:fe::9" }),
    };

    /// <summary>Alvos padrão: gateway local, DNS públicos (anycast) e endpoints regionais públicos da AWS usados por jogos.</summary>
    private static readonly (string Host, string Name)[] DefaultTargets =
    {
        ("1.1.1.1", "Cloudflare (1.1.1.1)"),
        ("8.8.8.8", "Google (8.8.8.8)"),
        ("dynamodb.sa-east-1.amazonaws.com", "AWS São Paulo"),
        ("dynamodb.us-east-1.amazonaws.com", "AWS Virgínia (EUA)"),
        ("dynamodb.eu-central-1.amazonaws.com", "AWS Frankfurt (Europa)"),
    };

    private static readonly string[] BenchmarkDomains =
    {
        "google.com", "youtube.com", "facebook.com", "instagram.com", "whatsapp.com",
        "microsoft.com", "amazon.com", "netflix.com", "twitch.tv", "steampowered.com",
    };

    private const string KvDnsSaved = "dns.saved";

    private readonly IMessageSink _sink;
    private readonly Database _db;
    private readonly ActionLog _actions;

    public NetService(IMessageSink sink, Database db, ActionLog actions)
    {
        _sink = sink;
        _db = db;
        _actions = actions;
        _actions.RegisterUndo("net.dns.set", async (data, ct) =>
        {
            var snap = data.Deserialize<DnsSnapshot>(Json.Options)!;
            await ApplySnapshotAsync(snap, ct).ConfigureAwait(false);
            return "DNS anterior restaurado.";
        });
    }

    private void Progress(double pct, string msg) => _sink.Emit("net.progress", new { percent = Math.Round(Math.Clamp(pct, 0, 100), 0), message = msg });

    [GeneratedRegex(@"^(?=.{1,253}$)([A-Za-z0-9-]{1,63}\.)*[A-Za-z0-9-]{1,63}$|^[0-9a-fA-F:.]+$")]
    private static partial Regex HostRegex();

    // ------------------------------------------------------------------ ping

    public async Task<List<PingResult>> PingAsync(IReadOnlyList<string>? targets, CancellationToken ct)
    {
        var list = new List<(string Host, string Name)>();
        if (targets is { Count: > 0 })
        {
            foreach (var t in targets.Take(10))
            {
                var h = t.Trim();
                if (!HostRegex().IsMatch(h)) throw new ServiceException("invalid_params", "Endereço inválido: " + t);
                list.Add((h, h));
            }
        }
        else
        {
            if (ActiveAdapter() is { } a && a.GetIPProperties().GatewayAddresses.Select(g => g.Address).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork) is { } gw)
                list.Add((gw.ToString(), "Roteador (gateway local)"));
            list.AddRange(DefaultTargets);
        }

        var results = new List<PingResult>();
        for (int i = 0; i < list.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Progress(i * 100.0 / list.Count, $"Medindo {list[i].Name}...");
            results.Add(await MeasureAsync(list[i].Host, list[i].Name, ct).ConfigureAwait(false));
        }
        Progress(100, "Teste concluído.");
        return results;
    }

    private static async Task<PingResult> MeasureAsync(string host, string name, CancellationToken ct)
    {
        IPAddress ip;
        try
        {
            ip = IPAddress.TryParse(host, out var parsed) ? parsed
                : (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false)).First();
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            return new PingResult(host, name, "icmp", null, null, null, null, null, 0, "Não foi possível resolver o endereço.");
        }

        // ICMP primeiro; se as 3 primeiras sondas falharem (ICMP bloqueado), usa conexão TCP na porta 443.
        string method = "icmp";
        using var ping = new Ping();
        var probe = new List<double?>();
        for (int i = 0; i < 3; i++) probe.Add(await IcmpOnce(ping, ip).ConfigureAwait(false));
        if (probe.All(p => p == null))
        {
            method = "tcp";
            probe.Clear();
        }
        var samples = new List<double?>(probe);
        while (samples.Count < Samples)
        {
            ct.ThrowIfCancellationRequested();
            samples.Add(method == "icmp" ? await IcmpOnce(ping, ip).ConfigureAwait(false) : await TcpOnce(ip, ct).ConfigureAwait(false));
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        return Summarize(host, name, method, samples);
    }

    internal static PingResult Summarize(string host, string name, string method, IReadOnlyList<double?> samples)
    {
        var ok = samples.Where(s => s.HasValue).Select(s => s!.Value).ToList();
        double loss = Math.Round((samples.Count - ok.Count) * 100.0 / samples.Count, 1);
        if (ok.Count == 0) return new PingResult(host, name, method, null, null, null, null, 100, samples.Count, "Sem resposta.");
        // Jitter: média das diferenças absolutas entre amostras consecutivas respondidas.
        double jitter = ok.Count > 1 ? ok.Zip(ok.Skip(1), (a, b) => Math.Abs(b - a)).Average() : 0;
        return new PingResult(host, name, method, Math.Round(ok.Average(), 1), Math.Round(ok.Min(), 1), Math.Round(ok.Max(), 1), Math.Round(jitter, 1), loss, samples.Count, null);
    }

    private static async Task<double?> IcmpOnce(Ping ping, IPAddress ip)
    {
        try
        {
            var r = await ping.SendPingAsync(ip, 1000).ConfigureAwait(false);
            return r.Status == IPStatus.Success ? r.RoundtripTime : null;
        }
        catch (PingException)
        {
            return null;
        }
    }

    private static async Task<double?> TcpOnce(IPAddress ip, CancellationToken ct)
    {
        using var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(1500);
        var sw = Stopwatch.StartNew();
        try
        {
            await s.ConnectAsync(new IPEndPoint(ip, 443), cts.Token).ConfigureAwait(false);
            return Math.Round(sw.Elapsed.TotalMilliseconds, 1);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    // ------------------------------------------------------------------ DNS

    internal static NetworkInterface? ActiveAdapter() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Where(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
            .OrderBy(n => n.GetIPProperties().GetIPv4Properties()?.Index ?? int.MaxValue)
            .FirstOrDefault();

    private static string[] StaticServers(string id, bool v6)
    {
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{(v6 ? "Tcpip6" : "Tcpip")}\Parameters\Interfaces\{id}");
        var v = k?.GetValue("NameServer") as string;
        return string.IsNullOrWhiteSpace(v) ? Array.Empty<string>() : v.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
    }

    public static DnsCurrent? Current()
    {
        var a = ActiveAdapter();
        if (a == null) return null;
        var servers = a.GetIPProperties().DnsAddresses.Select(x => x.ToString()).ToList();
        var stat = StaticServers(a.Id, false);
        string provider = stat.Length == 0 ? "dhcp"
            : Providers.FirstOrDefault(p => stat.All(s => p.V4.Contains(s)))?.Id ?? "custom";
        return new DnsCurrent(a.Name, servers, provider);
    }

    public async Task<DnsBenchmark> BenchmarkAsync(CancellationToken ct)
    {
        var cur = Current();
        var sets = new List<(string Id, string Name, string[] Servers)>();
        var curV4 = cur?.Servers.Where(s => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork).ToArray() ?? Array.Empty<string>();
        if (curV4.Length > 0) sets.Add(("current", "DNS atual" + (cur?.Provider == "dhcp" ? " (automático)" : ""), curV4));
        sets.AddRange(Providers.Select(p => (p.Id, p.Name, p.V4)));

        var results = new List<DnsBenchmarkEntry>();
        int total = sets.Count * BenchmarkDomains.Length, done = 0;
        foreach (var (id, name, servers) in sets)
        {
            var times = new List<double>();
            int failures = 0;
            var server = IPAddress.Parse(servers[0]);
            foreach (var domain in BenchmarkDomains)
            {
                ct.ThrowIfCancellationRequested();
                Progress(done++ * 100.0 / total, $"Testando {name}: {domain}");
                var ms = await QueryAsync(server, domain, ct).ConfigureAwait(false);
                if (ms is { } v) times.Add(v);
                else failures++;
            }
            results.Add(new DnsBenchmarkEntry(id, name, servers, times.Count > 0 ? Math.Round(times.Average(), 1) : null, failures));
        }
        Progress(100, "Teste de DNS concluído.");
        return new DnsBenchmark(cur, results);
    }

    /// <summary>Consulta A direta por UDP (sem o cache do Windows). Retorna o tempo em ms ou null.</summary>
    internal static async Task<double?> QueryAsync(IPAddress server, string domain, CancellationToken ct)
    {
        var q = BuildQuery((ushort)Random.Shared.Next(1, 65535), domain);
        using var udp = new UdpClient(server.AddressFamily);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(2000);
        var sw = Stopwatch.StartNew();
        try
        {
            await udp.SendAsync(q, new IPEndPoint(server, 53), cts.Token).ConfigureAwait(false);
            while (true)
            {
                var r = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (r.Buffer.Length >= 12 && r.Buffer[0] == q[0] && r.Buffer[1] == q[1])
                {
                    int rcode = r.Buffer[3] & 0x0F;
                    return rcode is 0 or 3 ? Math.Round(sw.Elapsed.TotalMilliseconds, 1) : null;
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static byte[] BuildQuery(ushort id, string domain)
    {
        var b = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in domain.TrimEnd('.').Split('.'))
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63) throw new ArgumentException("Domínio inválido: " + domain);
            b.Add((byte)bytes.Length);
            b.AddRange(bytes);
        }
        b.AddRange(new byte[] { 0, 0, 1, 0, 1 }); // fim, QTYPE A, QCLASS IN
        return b.ToArray();
    }

    internal sealed record DnsSnapshot(int Index, string AdapterId, string[] V4, string[] V6);

    public async Task<object> SetDnsAsync(string provider, string origin, CancellationToken ct)
    {
        if (!Native.IsAdministrator()) throw new ServiceException("not_admin", "Trocar o DNS exige o Zeno rodando como administrador.");
        var a = ActiveAdapter() ?? throw new ServiceException("no_network", "Nenhum adaptador de rede ativo com acesso à internet.");
        int index = a.GetIPProperties().GetIPv4Properties()?.Index ?? throw new ServiceException("no_network", "Adaptador sem IPv4.");
        var before = new DnsSnapshot(index, a.Id, StaticServers(a.Id, false), StaticServers(a.Id, true));

        DnsSnapshot target;
        string title;
        if (provider == "auto")
        {
            // Volta ao que havia antes da primeira troca feita pelo Zeno; se nada foi salvo, DHCP.
            var saved = _db.GetValue(KvDnsSaved) is { } js ? JsonSerializer.Deserialize<DnsSnapshot>(js, Json.Options) : null;
            target = saved is { } s && s.AdapterId == a.Id ? s with { Index = index } : new DnsSnapshot(index, a.Id, Array.Empty<string>(), Array.Empty<string>());
            title = "Voltar o DNS ao automático";
        }
        else
        {
            var p = Providers.FirstOrDefault(x => x.Id == provider) ?? throw new ServiceException("invalid_params", "Provedor de DNS inválido (cloudflare, google, quad9 ou auto).");
            target = new DnsSnapshot(index, a.Id, p.V4, a.Supports(NetworkInterfaceComponent.IPv6) ? p.V6 : Array.Empty<string>());
            if (_db.GetValue(KvDnsSaved) == null) _db.SetValue(KvDnsSaved, JsonSerializer.Serialize(before, Json.Options));
            title = "Trocar DNS para " + p.Name;
        }

        return await _actions.RunAsync<object>(origin, "net.dns.set", title, new { provider, adapter = a.Name }, before, async () =>
        {
            await ApplySnapshotAsync(target, ct).ConfigureAwait(false);
            if (provider == "auto") _db.DeleteValue(KvDnsSaved);
            return new { ok = true, message = provider == "auto" ? $"DNS de \"{a.Name}\" voltou ao anterior/automático." : $"DNS de \"{a.Name}\" trocado para {provider}." };
        }, _ => "Concluído; cache DNS limpo.").ConfigureAwait(false);
    }

    private static async Task ApplySnapshotAsync(DnsSnapshot s, CancellationToken ct)
    {
        var netsh = Proc.SystemExe("netsh.exe");
        var idx = s.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        async Task SetFamily(string fam, string[] servers)
        {
            if (servers.Length == 0)
            {
                await Proc.RunCheckedAsync(netsh, ["interface", fam, "set", "dnsservers", idx, "dhcp"], TimeSpan.FromSeconds(30), ct, "Configurar DNS automático").ConfigureAwait(false);
                return;
            }
            await Proc.RunCheckedAsync(netsh, ["interface", fam, "set", "dnsservers", idx, "static", servers[0], "primary", "validate=no"], TimeSpan.FromSeconds(30), ct, "Configurar DNS").ConfigureAwait(false);
            for (int i = 1; i < servers.Length; i++)
                await Proc.RunCheckedAsync(netsh, ["interface", fam, "add", "dnsservers", idx, servers[i], $"index={i + 1}", "validate=no"], TimeSpan.FromSeconds(30), ct, "Configurar DNS secundário").ConfigureAwait(false);
        }
        foreach (var v in s.V4.Concat(s.V6))
            if (!IPAddress.TryParse(v, out _)) throw new ServiceException("invalid_params", "Endereço de DNS inválido: " + v);
        await SetFamily("ipv4", s.V4).ConfigureAwait(false);
        try
        {
            await SetFamily("ipv6", s.V6).ConfigureAwait(false);
        }
        catch (ServiceException ex)
        {
            Log.Warn("DNS IPv6: " + ex.Message); // sem IPv6 no adaptador: segue com IPv4
        }
        await Proc.RunAsync(Proc.SystemExe("ipconfig.exe"), ["/flushdns"], TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
    }
}
