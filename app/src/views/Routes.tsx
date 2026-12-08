// Aba "Rotas": servidores do jogo, ping e o caminho da sua casa até eles, salto a salto.
import { Activity, Home, Route, Server, Trash2, Waypoints, Wifi } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { AppIcon, gameName, useGameArt } from '../components/AppIcon';
import { ProgressBox } from '../components/Modal';
import { Badge, Btn, Card, Empty, ErrorBox, LOOKS, PIcon, Pill, UHead } from '../components/ui';
import { errorMessage } from '../lib/client';
import * as f from '../lib/format';
import { useApp, useLive, useServiceData } from '../state';
import type { GameServers, NetProgress, RoutePing, RouteTrace, RouteZone } from '../types';

const STALE_MS = 5000;

const pingLevel = (ms: number | null | undefined): 'good' | 'warning' | 'critical' | 'neutral' =>
  ms == null ? 'neutral' : ms <= 40 ? 'good' : ms <= 90 ? 'warning' : 'critical';

const ZONE: Record<RouteZone, string> = { casa: 'Sua casa', provedor: 'Provedor', internet: 'Internet' };

/** Jogos para escolher: o aberto agora e os das sessões gravadas. */
function useGames(): { games: string[]; current: string | null } {
  const { latestGame, lastGameAt } = useLive();
  const sessions = useServiceData((c) => c.request('games.sessions'), []);
  const [now, setNow] = useState(Date.now());
  useEffect(() => {
    const t = setInterval(() => setNow(Date.now()), 2000);
    return () => clearInterval(t);
  }, []);
  const current = latestGame && now - lastGameAt < STALE_MS ? latestGame.process : null;
  const games = useMemo(() => {
    const list = (sessions.data?.sessions ?? []).map((s) => s.process);
    return [...new Set([...(current ? [current] : []), ...list])].slice(0, 12);
  }, [sessions.data, current]);
  return { games, current };
}

function GamePicker({ games, current, value, onChange }: { games: string[]; current: string | null; value: string | null; onChange: (p: string) => void }) {
  const arts = useGameArt(games);
  if (games.length === 0) {
    return (
      <Empty icon={<Route />} title="Nenhum jogo ainda">
        Abra um jogo com a captura ligada (aba Jogos). Ele aparece aqui e o Zeno começa a observar com quais servidores ele conversa.
      </Empty>
    );
  }
  return (
    <div className="game-pick" role="radiogroup" aria-label="Jogo">
      {games.map((g) => {
        const art = arts.get(g);
        return (
          <button key={g} type="button" role="radio" aria-checked={value === g} className="game-pick-item" onClick={() => onChange(g)}>
            <AppIcon src={art?.icon} name={gameName(g, art)} size={34} />
            <span className="game-pick-text">
              <b>{gameName(g, art)}</b>
              <span>{g === current ? 'Aberto agora' : g}</span>
            </span>
          </button>
        );
      })}
    </div>
  );
}

function RouteMap({ trace }: { trace: RouteTrace }) {
  const hops = trace.hops;
  const maxMs = Math.max(1, ...hops.map((h) => h.rttMs ?? 0));
  return (
    <div className="route-map">
      <div className="route-hop route-home">
        <span className="route-dot">
          <Home size={14} />
        </span>
        <div className="route-text">
          <b>Seu PC</b>
        </div>
      </div>
      {hops.map((h) => {
        const worst = trace.worstHop === h.ttl;
        const last = h === hops[hops.length - 1];
        return (
          <div key={h.ttl} className={`route-hop${worst ? ' worst' : ''}${h.ip ? '' : ' silent'}`} data-zone={h.zone ?? undefined}>
            <span className="route-dot">{last && trace.reached ? <Server size={13} /> : h.ttl}</span>
            <div className="route-text">
              <b>{h.ip ? (h.host ?? h.ip) : 'Não respondeu'}</b>
              <span>
                {h.ip && h.host ? `${h.ip} · ` : ''}
                {h.zone ? ZONE[h.zone] : 'Roteador que não responde a ping (normal)'}
              </span>
            </div>
            <div className="route-ms">
              {h.rttMs != null ? (
                <>
                  <span className="route-bar">
                    <span style={{ width: `${Math.max(3, (h.rttMs / maxMs) * 100)}%` }} data-level={pingLevel(h.rttMs)} />
                  </span>
                  <b>{f.num(h.rttMs, 0)} ms</b>
                </>
              ) : (
                <span className="muted">—</span>
              )}
            </div>
          </div>
        );
      })}
    </div>
  );
}

function ServerRow({ ip, port, active, packets, ping, busy, onPing, onTrace, onForget }: {
  ip: string;
  port: number;
  active?: boolean;
  packets?: number;
  ping: RoutePing | null | undefined;
  busy: boolean;
  onPing: () => void;
  onTrace: () => void;
  onForget?: () => void;
}) {
  return (
    <tr>
      <td>
        <div className="cell-title">
          {active ? <span className="live-dot" aria-label="Em uso agora" /> : null} {ip}
          <span className="muted">:{port}</span>
        </div>
        <div className="cell-sub">{packets != null ? `${packets.toLocaleString('pt-BR')} pacotes` : active === false ? 'Visto antes' : ''}</div>
      </td>
      <td>
        {ping ? (
          ping.avgMs != null ? (
            <Badge level={pingLevel(ping.avgMs)}>
              {ping.samples > 0 ? `${f.num(ping.avgMs, 0)} ms · jitter ${f.num(ping.jitterMs, 1)} ms · perda ${f.pct(ping.lossPct)}` : `${f.num(ping.avgMs, 0)} ms (última medição)`}
            </Badge>
          ) : (
            <span className="help">Não responde a ping</span>
          )
        ) : (
          <span className="muted">—</span>
        )}
      </td>
      <td className="nowrap" style={{ textAlign: 'right' }}>
        <Btn small onClick={onPing} disabled={busy}>
          <Activity size={13} /> Ping
        </Btn>{' '}
        <Btn small onClick={onTrace} disabled={busy}>
          <Waypoints size={13} /> Ver caminho
        </Btn>
        {onForget ? (
          <>
            {' '}
            <Btn small onClick={onForget} disabled={busy} title="Esquecer este servidor" aria-label="Esquecer este servidor">
              <Trash2 size={13} />
            </Btn>
          </>
        ) : null}
      </td>
    </tr>
  );
}

export function RoutesView() {
  const { client, running, toast } = useApp();
  const { games, current } = useGames();
  const [game, setGame] = useState<string | null>(null);
  const selected = game ?? current ?? games[0] ?? null;
  const [servers, setServers] = useState<GameServers | null>(null);
  const [serversError, setServersError] = useState<string | null>(null);
  const [pings, setPings] = useState<Record<string, RoutePing>>({});
  const [busy, setBusy] = useState<string | null>(null);
  const [trace, setTrace] = useState<RouteTrace | null>(null);
  const [traceError, setTraceError] = useState<string | null>(null);
  const [progress, setProgress] = useState<NetProgress | null>(null);
  const art = useGameArt(selected ? [selected] : []).get(selected ?? '');

  // Atualiza os servidores a cada 3 s enquanto a aba estiver aberta.
  useEffect(() => {
    if (!running || !selected) return;
    let cancelled = false;
    const load = (): void => {
      client.request('routes.servers', { process: selected }).then(
        (r) => {
          if (cancelled) return;
          setServers(r);
          setServersError(null);
        },
        (e: unknown) => !cancelled && setServersError(errorMessage(e))
      );
    };
    setServers(null);
    load();
    const t = setInterval(load, 3000);
    return () => {
      cancelled = true;
      clearInterval(t);
    };
  }, [client, running, selected]);

  const ping = async (ip: string): Promise<void> => {
    setBusy(ip);
    try {
      const r = await client.request('routes.ping', { ip, process: selected ?? undefined });
      setPings((p) => ({ ...p, [ip]: r }));
    } catch (e) {
      toast(errorMessage(e), true);
    } finally {
      setBusy(null);
    }
  };

  const runTrace = async (ip: string): Promise<void> => {
    setBusy(ip);
    setTrace(null);
    setTraceError(null);
    setProgress(null);
    const off = client.subscribe('routes.progress', setProgress);
    try {
      setTrace(await client.request('routes.trace', { ip }));
    } catch (e) {
      setTraceError(errorMessage(e));
    } finally {
      off();
      setBusy(null);
    }
  };

  const forget = async (ip: string): Promise<void> => {
    if (!selected) return;
    try {
      await client.request('routes.forget', { process: selected, ip });
      setServers((s) => (s ? { ...s, learned: s.learned.filter((l) => l.ip !== ip) } : s));
    } catch (e) {
      toast(errorMessage(e), true);
    }
  };

  const liveIps = new Set(servers?.live.map((s) => s.ip));
  const learned = (servers?.learned ?? []).filter((l) => !liveIps.has(l.ip));

  return (
    <>
      <div className="page-head">
        <div>
          <h1>Rotas</h1>
          <div className="sub">O caminho da sua casa até o servidor do jogo, e onde o ping sobe.</div>
        </div>
      </div>

      <Card>
        <h2>Jogo</h2>
        <GamePicker games={games} current={current} value={selected} onChange={(g) => { setGame(g); setTrace(null); setPings({}); }} />
      </Card>

      {selected ? (
        <Card className="mt">
          <div className="card-head">
            <UHead
              icon={<AppIcon src={art?.icon} name={gameName(selected, art)} size={38} />}
              title={`Servidores de ${gameName(selected, art)}`}
              sub={servers?.pid ? 'Observando a conexão do jogo em tempo real' : 'O jogo não está aberto agora'}
            />
          </div>
          {serversError ? <ErrorBox message={serversError} /> : null}
          {servers?.watchError ? <div className="note">{servers.watchError}</div> : null}
          {servers && servers.live.length === 0 && learned.length === 0 ? (
            <Empty icon={<Wifi />} title={servers.pid ? 'Esperando o jogo conectar' : 'Nenhum servidor conhecido'}>
              {servers.pid
                ? 'Entre numa partida: o Zeno descobre sozinho o servidor com que o jogo troca pacotes.'
                : 'Abra o jogo e jogue uma partida com o Zeno aberto. Os servidores ficam salvos para você testar depois.'}
            </Empty>
          ) : servers ? (
            <div className="table-wrap">
              <table className="data">
                <thead>
                  <tr>
                    <th>Servidor</th>
                    <th>Ping</th>
                    <th />
                  </tr>
                </thead>
                <tbody>
                  {servers.live.map((s) => (
                    <ServerRow key={s.ip + s.port} ip={s.ip} port={s.port} active={s.active} packets={s.packets} ping={pings[s.ip]} busy={busy != null} onPing={() => void ping(s.ip)} onTrace={() => void runTrace(s.ip)} />
                  ))}
                  {learned.map((s) => (
                    <ServerRow
                      key={s.ip}
                      ip={s.ip}
                      port={s.port}
                      active={false}
                      ping={pings[s.ip] ?? (s.lastPingMs != null ? { ip: s.ip, avgMs: s.lastPingMs, minMs: null, maxMs: null, jitterMs: null, lossPct: null, samples: 0 } : null)}
                      busy={busy != null}
                      onPing={() => void ping(s.ip)}
                      onTrace={() => void runTrace(s.ip)}
                      onForget={() => void forget(s.ip)}
                    />
                  ))}
                </tbody>
              </table>
            </div>
          ) : null}
          <p className="help">Só são listados endereços públicos com que o jogo trocou pacotes UDP. O servidor da partida costuma ser o de mais pacotes.</p>
        </Card>
      ) : null}

      {busy && !trace && progress ? (
        <Card className="mt">
          <ProgressBox progress={progress} title="Traçando o caminho" fallback="Enviando pacotes…" />
        </Card>
      ) : null}
      {traceError ? (
        <Card className="mt">
          <ErrorBox message={traceError} />
        </Card>
      ) : null}
      {trace ? (
        <Card className="mt">
          <div className="card-head">
            <UHead icon={<PIcon icon={<Waypoints />} look={LOOKS.net} />} title={`Caminho até ${trace.target}`} sub={`${trace.hops.length} saltos${trace.reached ? '' : ' (o servidor não responde a ping)'}`} />
            <Pill icon={<Waypoints size={16} />} busy={busy === trace.target} disabled={busy != null} onClick={() => void runTrace(trace.target)}>
              Traçar de novo
            </Pill>
          </div>
          <div className={`note${trace.worstHop ? ' warn' : ''}`}>{trace.analysis}</div>
          <RouteMap trace={trace} />
        </Card>
      ) : null}
    </>
  );
}
