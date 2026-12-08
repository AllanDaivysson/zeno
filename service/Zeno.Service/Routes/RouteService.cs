using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using Zeno.Service.Data;
using Zeno.Service.Protocol;

namespace Zeno.Service.Routes;

public sealed record GameServer(string Ip, int Port, long Packets, long Bytes, string LastSeen, bool Active);

public sealed record LearnedServer(string Ip, int Port, string LastSeen, double? LastPingMs);

public sealed record GameServers(string? Process, int? Pid, bool Watching, string? WatchError, IReadOnlyList<GameServer> Live, IReadOnlyList<LearnedServer> Learned);

/// <summary>Zone: "casa" (rede local), "provedor" (CGNAT 100.64/10 do provedor) ou "internet".</summary>
public sealed record RouteHop(int Ttl, string? Ip, double? RttMs, double? LossPct, string? Host, string? Zone);

public sealed record RouteTrace(string Target, bool Reached, IReadOnlyList<RouteHop> Hops, string Analysis, int? WorstHop);

public sealed record RoutePing(string Ip, double? AvgMs, double? MinMs, double? MaxMs, double? JitterMs, double? LossPct, int Samples);

/// <summary>
/// Diagnóstico de rota dos jogos. Descobre os servidores com que o jogo troca pacotes UDP
/// (ETW Microsoft-Windows-Kernel-Network, só enquanto alguém pede), mede o ping e traça o
/// caminho salto a salto (ICMP com TTL crescente), apontando onde a latência sobe.
/// </summary>
public sealed class RouteService : IDisposable
{
    private static readonly Guid KernelNetwork = new("7DD42A49-5329-4832-8DFD-43D979153A88");
    private const string SessionName = "Zeno-Routes";
    private const string LearnedPrefix = "routes:servers:";
    /// <summary>A observação para sozinha se ninguém consultar por este tempo.</summary>
    private static readonly TimeSpan IdleStop = TimeSpan.FromMinutes(2);

    private readonly IMessageSink _sink;
    private readonly Database _db;
    private readonly object _lock = new();
    private TraceEventSession? _session;
    private Thread? _thread;
    private string? _watchError;
    private DateTime _lastQuery;
    private Timer? _idleTimer;

    /// <summary>pid → (ip:porta → contadores).</summary>
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<(string Ip, int Port), Counter>> _flows = new();

    private sealed class Counter
    {
        public long Packets;
        public long Bytes;
        public long LastTicks;
    }

    public RouteService(IMessageSink sink, Database db)
    {
        _sink = sink;
        _db = db;
    }

    // ------------------------------------------------------------------ servidores do jogo

    /// <summary>Servidores do processo (o jogo aberto, se não informado). Liga a observação ETW se precisar.</summary>
    public GameServers Servers(string? process)
    {
        _lastQuery = DateTime.UtcNow;
        EnsureWatching();
        var (pid, name) = FindGame(process);
        var live = new List<GameServer>();
        if (pid is { } p && _flows.TryGetValue(p, out var flows))
        {
            var now = Environment.TickCount64;
            live = flows
                .Where(kv => now - kv.Value.LastTicks < 120_000)
                .Select(kv => new GameServer(kv.Key.Ip, kv.Key.Port, kv.Value.Packets, kv.Value.Bytes,
                    Iso.Utc(DateTime.UtcNow - TimeSpan.FromMilliseconds(now - kv.Value.LastTicks)), now - kv.Value.LastTicks < 5_000))
                .OrderByDescending(s => s.Active).ThenByDescending(s => s.Packets)
                .Take(12)
                .ToList();
            // Servidor de partida: troca muitos pacotes UDP de forma contínua. Guarda para testar depois, com o jogo no menu.
            if (name != null)
                Learn(name, live.Where(s => s.Packets >= 200).Select(s => (s.Ip, s.Port)));
        }
        return new GameServers(name, pid, _session != null, _watchError, live, name != null ? Learned(name) : new List<LearnedServer>());
    }

    public List<LearnedServer> Learned(string process)
    {
        try
        {
            var json = _db.GetValue(LearnedPrefix + process.ToLowerInvariant());
            return json == null ? new() : JsonSerializer.Deserialize<List<LearnedServer>>(json, Json.Options) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private void Learn(string process, IEnumerable<(string Ip, int Port)> servers)
    {
        var add = servers.ToList();
        if (add.Count == 0) return;
        var list = Learned(process);
        var now = Iso.Utc(DateTime.UtcNow);
        foreach (var (ip, port) in add)
        {
            list.RemoveAll(s => s.Ip == ip);
            list.Insert(0, new LearnedServer(ip, port, now, null));
        }
        SaveLearned(process, list);
    }

    private void SaveLearned(string process, List<LearnedServer> list) =>
        _db.SetValue(LearnedPrefix + process.ToLowerInvariant(), JsonSerializer.Serialize(list.Take(30).ToList(), Json.Options));

    public void Forget(string process, string? ip)
    {
        if (ip == null) _db.DeleteValue(LearnedPrefix + process.ToLowerInvariant());
        else
        {
            var list = Learned(process);
            list.RemoveAll(s => s.Ip == ip);
            SaveLearned(process, list);
        }
    }

    /// <summary>Processo do jogo: o informado (se estiver aberto) ou o que mais manda UDP entre os conhecidos.</summary>
    private (int? Pid, string? Name) FindGame(string? process)
    {
        if (!string.IsNullOrWhiteSpace(process))
        {
            var name = process.Trim();
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)))
                using (p)
                    return (p.Id, name);
            return (null, name);
        }
        return (null, null);
    }

    private void EnsureWatching()
    {
        lock (_lock)
        {
            if (_session != null) return;
            if (!(TraceEventSession.IsElevated() ?? false))
            {
                _watchError = "Para ver os servidores do jogo, o Zeno precisa rodar como administrador.";
                return;
            }
            try
            {
                var session = new TraceEventSession(SessionName) { StopOnDispose = true };
                session.EnableProvider(KernelNetwork, TraceEventLevel.Informational, 0x10 | 0x20); // IPv4 | IPv6
                session.Source.Dynamic.All += OnEvent;
                _session = session;
                _watchError = null;
                _thread = new Thread(() =>
                {
                    try { session.Source.Process(); }
                    catch (Exception ex) { Log.Warn("ETW de rede parou: " + ex.Message); }
                })
                { IsBackground = true, Name = "zeno-routes-etw" };
                _thread.Start();
                _idleTimer = new Timer(_ => StopIfIdle(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
                Log.Info("Observação de rede (ETW) iniciada.");
            }
            catch (Exception ex)
            {
                _watchError = "Não foi possível observar a rede: " + ex.Message;
                Log.Warn(_watchError);
            }
        }
    }

    private void StopIfIdle()
    {
        if (DateTime.UtcNow - _lastQuery < IdleStop) return;
        Stop();
    }

    private void Stop()
    {
        lock (_lock)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            if (_session == null) return;
            try { _session.Dispose(); }
            catch (Exception ex) { Log.Warn("Parar ETW: " + ex.Message); }
            _session = null;
            _flows.Clear();
            Log.Info("Observação de rede (ETW) parada.");
        }
    }

    // Eventos UDP do provedor Kernel-Network: 42/43 (IPv4 envio/recebimento), 58/59 (IPv6).
    private void OnEvent(TraceEvent e)
    {
        int id = (int)e.ID;
        if (id is not (42 or 43 or 58 or 59)) return;
        try
        {
            int pid = Convert.ToInt32(e.PayloadByName("PID"));
            if (pid <= 4) return;
            bool send = id is 42 or 58;
            var remote = Addr(e.PayloadByName(send ? "daddr" : "saddr"));
            if (remote == null || !IsPublic(remote)) return;
            int port = Port(e.PayloadByName(send ? "dport" : "sport"));
            int size = Convert.ToInt32(e.PayloadByName("size"));
            var flows = _flows.GetOrAdd(pid, _ => new());
            if (flows.Count > 2000) return;
            var c = flows.GetOrAdd((remote.ToString(), port), _ => new Counter());
            Interlocked.Increment(ref c.Packets);
            Interlocked.Add(ref c.Bytes, size);
            c.LastTicks = Environment.TickCount64;
        }
        catch (Exception)
        {
            // evento com formato inesperado: ignora
        }
    }

    private static IPAddress? Addr(object? v) => v switch
    {
        IPAddress a => a,
        string s when IPAddress.TryParse(s, out var a) => a,
        int i => new IPAddress(BitConverter.GetBytes(i)),
        uint u => new IPAddress(BitConverter.GetBytes(u)),
        byte[] b when b.Length is 4 or 16 => new IPAddress(b),
        _ => null,
    };

    /// <summary>As portas vêm em ordem de rede no evento.</summary>
    private static int Port(object? v)
    {
        int p = Convert.ToInt32(v);
        return (ushort)IPAddress.NetworkToHostOrder((short)p);
    }

    internal static bool IsPublic(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return false;
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
            return !(a.IsIPv6LinkLocal || a.IsIPv6Multicast || a.IsIPv6SiteLocal || a.GetAddressBytes()[0] is 0xfc or 0xfd);
        var b = a.GetAddressBytes();
        return !(b[0] == 10 || b[0] == 0 || b[0] >= 224 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                 || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127));
    }

    // ------------------------------------------------------------------ ping e traceroute

    public async Task<RoutePing> PingAsync(string ip, int samples, CancellationToken ct)
    {
        var addr = ParsePublic(ip);
        var times = new List<double>();
        using var ping = new Ping();
        for (int i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var r = await ping.SendPingAsync(addr, TimeSpan.FromMilliseconds(1500), null, null, ct).ConfigureAwait(false);
                if (r.Status == IPStatus.Success) times.Add(r.RoundtripTime);
            }
            catch (PingException)
            {
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        double loss = (samples - times.Count) * 100.0 / samples;
        if (times.Count == 0) return new RoutePing(ip, null, null, null, null, loss, samples);
        double jitter = times.Count > 1 ? times.Zip(times.Skip(1), (a, b) => Math.Abs(a - b)).Average() : 0;
        return new RoutePing(ip, Math.Round(times.Average(), 1), times.Min(), times.Max(), Math.Round(jitter, 1), Math.Round(loss, 1), samples);
    }

    /// <summary>Atualiza o último ping de um servidor aprendido.</summary>
    public void RecordPing(string process, string ip, double? ms)
    {
        var list = Learned(process);
        var i = list.FindIndex(s => s.Ip == ip);
        if (i < 0) return;
        list[i] = list[i] with { LastPingMs = ms };
        SaveLearned(process, list);
    }

    public async Task<RouteTrace> TraceAsync(string ip, CancellationToken ct)
    {
        var target = ParsePublic(ip);
        const int maxHops = 30, probes = 3;
        var hops = new List<RouteHop>();
        bool reached = false;
        using var ping = new Ping();
        var buffer = new byte[32];
        int silentInARow = 0;
        for (int ttl = 1; ttl <= maxHops && !reached; ttl++)
        {
            ct.ThrowIfCancellationRequested();
            _sink.Emit("routes.progress", new { percent = Math.Min(95, ttl * 100 / maxHops), message = $"Salto {ttl}…" });
            IPAddress? hopIp = null;
            var rtts = new List<double>();
            for (int k = 0; k < probes; k++)
            {
                try
                {
                    var r = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(1200), buffer, new PingOptions(ttl, true), ct).ConfigureAwait(false);
                    if (r.Status is IPStatus.TtlExpired or IPStatus.Success)
                    {
                        hopIp ??= r.Address;
                        // Na resposta de TTL expirado, RoundtripTime vem 0: mede com outro ping direto ao salto.
                        if (r.Status == IPStatus.Success) { rtts.Add(r.RoundtripTime); reached = true; }
                    }
                }
                catch (PingException)
                {
                }
            }
            if (hopIp != null && !reached)
            {
                for (int k = 0; k < probes; k++)
                {
                    try
                    {
                        var r = await ping.SendPingAsync(hopIp, TimeSpan.FromMilliseconds(1200), buffer, null, ct).ConfigureAwait(false);
                        if (r.Status == IPStatus.Success) rtts.Add(r.RoundtripTime);
                    }
                    catch (PingException)
                    {
                    }
                }
            }
            silentInARow = hopIp == null ? silentInARow + 1 : 0;
            hops.Add(new RouteHop(ttl, hopIp?.ToString(), rtts.Count > 0 ? Math.Round(rtts.Average(), 1) : null,
                hopIp == null ? null : Math.Round((probes - rtts.Count) * 100.0 / probes), null, hopIp == null ? null : Zone(hopIp)));
            // Muitos saltos seguidos sem resposta: o destino bloqueia ICMP; para de procurar.
            if (silentInARow >= 5) break;
        }
        while (hops.Count > 0 && hops[^1].Ip == null) hops.RemoveAt(hops.Count - 1);
        hops = await ResolveNamesAsync(hops, ct).ConfigureAwait(false);
        var (analysis, worst) = Analyze(hops, reached);
        _sink.Emit("routes.progress", new { percent = 100, message = "Caminho traçado." });
        return new RouteTrace(ip, reached, hops, analysis, worst);
    }

    private static async Task<List<RouteHop>> ResolveNamesAsync(List<RouteHop> hops, CancellationToken ct)
    {
        var tasks = hops.Select(async h =>
        {
            if (h.Ip == null || h.Zone == "casa") return h;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                var entry = await Dns.GetHostEntryAsync(h.Ip, cts.Token).ConfigureAwait(false);
                return entry.HostName != h.Ip ? h with { Host = entry.HostName } : h;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return h;
            }
        });
        return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
    }

    /// <summary>Acha o salto onde a latência sobe mais (e se mantém nos saltos seguintes).</summary>
    internal static (string Text, int? WorstHop) Analyze(List<RouteHop> hops, bool reached)
    {
        var measured = hops.Where(h => h.RttMs != null).ToList();
        if (measured.Count < 2)
            return ("Poucos saltos responderam; não dá para dizer onde a latência sobe.", null);
        int? worst = null;
        double worstJump = 0;
        for (int i = 1; i < measured.Count; i++)
        {
            double prev = measured[i - 1].RttMs!.Value;
            double cur = measured[i].RttMs!.Value;
            // O aumento só conta se os saltos seguintes também ficarem altos (roteadores respondem ICMP devagar).
            var after = measured.Skip(i).Select(h => h.RttMs!.Value).ToList();
            double floor = after.Min();
            double jump = Math.Min(cur, floor) - prev;
            if (jump > worstJump)
            {
                worstJump = jump;
                worst = measured[i].Ttl;
            }
        }
        var last = measured[^1].RttMs!.Value;
        string text;
        if (worst == null || worstJump < 15)
            text = $"A latência sobe aos poucos até {last:0} ms, sem um ponto ruim isolado.";
        else
        {
            var h = hops.First(x => x.Ttl == worst);
            string where = h.Zone switch
            {
                "casa" => "dentro da sua casa (roteador/Wi-Fi)",
                "provedor" => "dentro da rede do seu provedor de internet",
                _ => "no meio do caminho, entre redes",
            };
            text = $"O maior aumento é no salto {worst} ({h.Host ?? h.Ip}): +{worstJump:0} ms, {where}.";
            if (h.Zone == "casa") text += " Se estiver no Wi-Fi, teste com cabo.";
            else if (h.Zone == "provedor") text += " Se isso se repetir em horários diferentes, vale reclamar com o provedor; uma rota alternativa só ajuda depois desse trecho.";
            else text += " Esse é o tipo de trecho que uma rota alternativa pode evitar.";
        }
        if (!reached) text += " O servidor do jogo não responde a ping; o último salto mostrado é o mais perto dele que respondeu.";
        return (text, worstJump >= 15 ? worst : null);
    }

    internal static string Zone(IPAddress a)
    {
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return "provedor";
            if (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)) return "casa";
            return "internet";
        }
        return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.GetAddressBytes()[0] is 0xfc or 0xfd ? "casa" : "internet";
    }

    private static IPAddress ParsePublic(string ip)
    {
        if (!IPAddress.TryParse(ip?.Trim(), out var a) || !IsPublic(a))
            throw new ServiceException("invalid_params", "Endereço IP inválido.");
        return a;
    }

    public void Dispose() => Stop();
}
