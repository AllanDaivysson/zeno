import { Gamepad2, History, Play, RotateCw, Square, Timer } from 'lucide-react';
import { memo, useEffect, useState } from 'react';
import { Legend, LineChart } from '../components/charts';
import { OverlaySettings } from '../components/OverlaySettings';
import { AppIcon, gameName, useGameArt } from '../components/AppIcon';
import { AsyncView, Badge, Btn, Card, Empty, LOOKS, PIcon, Pill, ULine, UHead } from '../components/ui';
import { errorMessage } from '../lib/client';
import * as f from '../lib/format';
import { useApp, useLive, useServiceData } from '../state';
import type { GameArtInfo, GameFrame, GameSession } from '../types';

/** Sem eventos `game` há mais que isso = nenhum jogo apresentando frames. */
const STALE_MS = 3500;

function Tile({ label, value, alt }: { label: string; value: string; alt?: string }) {
  return (
    <div>
      <div className="tile-label">{label}</div>
      <div className="tile-value">{value}</div>
      {alt ? <div className="tile-alt">{alt}</div> : null}
    </div>
  );
}

function LivePanel({ frames, latest }: { frames: GameFrame[]; latest: GameFrame }) {
  const art = useGameArt([latest.process]).get(latest.process);
  const x = frames.map((_, i) => i - frames.length + 1);
  const xFormat = (v: number): string => (v === 0 ? 'agora' : `${v} s`);
  return (
    <>
      <div className="grid" style={{ gridTemplateColumns: 'minmax(0, 1.1fr) minmax(0, 1fr)' }}>
        <Card className="ov">
          {art?.banner ? <img className="game-banner" src={art.banner} alt="" /> : null}
          <div className="card-head">
            <span className="game-title">
              <AppIcon src={art?.icon} name={gameName(latest.process, art)} size={40} />
              <span>
                <span className="game-name">
                  <span className="live-dot" aria-hidden="true" />
                  {gameName(latest.process, art)}
                </span>
                <span className="game-proc">{latest.process}{art?.store ? ` · ${art.store}` : ''}</span>
              </span>
            </span>
            <span className="sub" title="Aplicativo em primeiro plano que está desenhando frames (pode não ser um jogo)">
              PID {latest.pid}
            </span>
          </div>
          <div className="fps-hero">
            <div className="fps-num">
              {f.fps(latest.fps)}
              <small>FPS</small>
            </div>
            <div className="tiles">
              <Tile label="Frametime" value={f.ms(latest.frameTimeMs)} />
              <Tile label="1% low" value={f.fps(latest.fps1Low)} alt="FPS" />
              <Tile label="0,1% low" value={f.fps(latest.fps01Low)} alt="FPS" />
              <Tile label="Média 60 s" value={f.fps(frames.reduce((s, g) => s + g.fps, 0) / frames.length)} alt="FPS" />
            </div>
          </div>
          <p className="note">1% e 0,1% low calculados numa janela móvel de 30 segundos.</p>
        </Card>
        <Card>
          <h2>Hardware durante a captura</h2>
          <div className="tiles">
            <Tile label="CPU" value={f.pct(latest.cpuLoadPct)} alt={`${f.temp(latest.cpuTempC)} · ${f.clock(latest.cpuClockMhz)}`} />
            <Tile label="GPU" value={f.pct(latest.gpuLoadPct)} alt={`${f.temp(latest.gpuTempC)} · ${f.mhz(latest.gpuCoreClockMhz)} / ${f.mhz(latest.gpuMemClockMhz)}`} />
            <Tile label="RAM" value={f.mb(latest.ramUsedMb)} alt={latest.ramClockMhz != null ? f.mhz(latest.ramClockMhz) : undefined} />
            <Tile label="VRAM" value={f.mb(latest.vramUsedMb)} />
          </div>
          {latest.gpuLoadPct != null && latest.cpuLoadPct != null ? (
            <p className="note">{bottleneckHint(latest)}</p>
          ) : null}
        </Card>
      </div>
      <Card className="chart mt">
        <div className="grid two">
          <div>
            <h3>FPS</h3>
            <Legend items={[{ label: 'FPS', color: 'var(--series-cpu)', value: f.fps(latest.fps) }]} />
            <LineChart series={[{ key: 'fps', label: 'FPS', color: 'var(--series-cpu)', values: frames.map((g) => g.fps) }]} x={x} xFormat={xFormat} yFormat={(v) => String(Math.round(v))} height={180} empty="Coletando frames…" />
          </div>
          <div>
            <h3>Frametime (ms)</h3>
            <Legend items={[{ label: 'Frametime', color: 'var(--series-frametime)', value: f.ms(latest.frameTimeMs) }]} />
            <LineChart
              series={[{ key: 'ft', label: 'Frametime', color: 'var(--series-frametime)', values: frames.map((g) => g.frameTimeMs) }]}
              x={x}
              xFormat={xFormat}
              yFormat={(v) => f.num(v, v < 10 ? 1 : 0)}
              height={180}
              empty="Coletando frames…"
            />
          </div>
        </div>
      </Card>
    </>
  );
}

function bottleneckHint(g: GameFrame): string {
  const cpu = g.cpuLoadPct ?? 0;
  const gpu = g.gpuLoadPct ?? 0;
  if (gpu >= 95) return 'A GPU está no limite: ela é quem define o FPS agora (normal em jogos pesados).';
  if (gpu < 75 && cpu >= 85) return 'A GPU está folgada e a CPU alta: o processador pode estar limitando o FPS.';
  if (gpu < 60) return 'A GPU está folgada: pode haver limite de FPS/VSync ativo ou gargalo de CPU em um núcleo.';
  return 'CPU e GPU com folga equilibrada.';
}

function SessionDetail({ s }: { s: GameSession }) {
  const x = s.timeline.map((p) => p.t);
  return (
    <div className="chart" style={{ padding: '6px 0 4px' }}>
      <div className="grid two">
        <div>
          <h3>FPS ao longo da sessão</h3>
          <LineChart series={[{ key: 'fps', label: 'FPS', color: 'var(--series-cpu)', values: s.timeline.map((p) => p.fps) }]} x={x} xFormat={(t) => f.duration(t)} yFormat={(v) => String(Math.round(v))} height={170} empty="Sessão sem linha do tempo." />
        </div>
        <div>
          <h3>Uso de CPU e GPU (%)</h3>
          <LineChart
            series={[
              { key: 'cpu', label: 'CPU', color: 'var(--series-cpu)', values: s.timeline.map((p) => p.cpuLoad) },
              { key: 'gpu', label: 'GPU', color: 'var(--series-gpu)', values: s.timeline.map((p) => p.gpuLoad) }
            ]}
            x={x}
            xFormat={(t) => f.duration(t)}
            yFormat={(v) => `${Math.round(v)}%`}
            yMax={100}
            height={170}
            empty="Sessão sem linha do tempo."
          />
        </div>
      </div>
    </div>
  );
}

const Sessions = memo(function Sessions() {
  const sessions = useServiceData((c) => c.request('games.sessions'), []);
  const [open, setOpen] = useState<string | null>(null);
  return (
    <Card className="mt">
      <div className="card-head">
        <h2>Sessões gravadas</h2>
        <Btn small onClick={sessions.reload} busy={sessions.loading}>
          <RotateCw size={13} /> Atualizar
        </Btn>
      </div>
      <AsyncView state={sessions} loadingText="Carregando sessões…">
        {({ sessions: list }) =>
          list.length === 0 ? (
            <Empty icon={<History />} title="Nenhuma sessão gravada ainda">
              Com a captura ligada, toda partida que passar de 10 segundos a pelo menos 15 FPS é gravada aqui com FPS médio e lows.
            </Empty>
          ) : (
            <table className="data">
              <thead>
                <tr>
                  <th>Jogo</th>
                  <th>Início</th>
                  <th>Duração</th>
                  <th>FPS médio</th>
                  <th>1% low</th>
                  <th>0,1% low</th>
                  <th>CPU máx.</th>
                  <th>GPU máx.</th>
                </tr>
              </thead>
              <tbody>
                <SessionRows list={list} open={open} setOpen={setOpen} />
              </tbody>
            </table>
          )
        }
      </AsyncView>
    </Card>
  );
});

function SessionRows({ list, open, setOpen }: { list: GameSession[]; open: string | null; setOpen: (id: string | null) => void }) {
  const arts = useGameArt(list.map((s) => s.process));
  return (
    <>
      {list.map((s) => (
        <SessionRow key={s.id} s={s} art={arts.get(s.process)} open={open === s.id} onToggle={() => setOpen(open === s.id ? null : s.id)} />
      ))}
    </>
  );
}

function SessionRow({ s, art, open, onToggle }: { s: GameSession; art: GameArtInfo | null | undefined; open: boolean; onToggle: () => void }) {
  return (
    <>
      <tr className={`clickable${open ? ' selected' : ''}`} onClick={onToggle} aria-expanded={open} tabIndex={0} onKeyDown={(e) => (e.key === 'Enter' || e.key === ' ') && onToggle()}>
        <td>
          <span className="game-cell" title={s.process}>
            <AppIcon src={art?.icon} name={gameName(s.process, art)} size={26} />
            <b>{gameName(s.process, art)}</b>
          </span>
        </td>
        <td>{f.dateTime(s.startedAt)}</td>
        <td>{f.duration(s.durationSec)}</td>
        <td>
          <b>{f.fps(s.avgFps)}</b>
        </td>
        <td>{f.fps(s.fps1Low)}</td>
        <td>{f.fps(s.fps01Low)}</td>
        <td>{f.temp(s.maxCpuTempC)}</td>
        <td>{f.temp(s.maxGpuTempC)}</td>
      </tr>
      {open ? (
        <tr>
          <td colSpan={8} style={{ textAlign: 'left' }}>
            <SessionDetail s={s} />
          </td>
        </tr>
      ) : null}
    </>
  );
}

export function Games() {
  const { client, capturing, setCapturing, running, toast } = useApp();
  const { game, latestGame, lastGameAt } = useLive();
  const [busy, setBusy] = useState(false);
  const [now, setNow] = useState(Date.now());
  useEffect(() => {
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, []);

  const toggle = async (): Promise<void> => {
    setBusy(true);
    try {
      if (capturing) {
        await client.request('games.stop');
        setCapturing(false);
      } else {
        await client.request('games.start');
        setCapturing(true);
      }
    } catch (e) {
      toast(errorMessage(e), true);
    } finally {
      setBusy(false);
    }
  };

  const live = capturing && latestGame && now - lastGameAt < STALE_MS;

  return (
    <>
      <div className="page-head">
        <div>
          <h1>Jogos</h1>
          <div className="sub">FPS, frametime e lows medidos com o PresentMon, junto com os sensores.</div>
        </div>
        <div className="actions">
          {capturing ? <Badge level="critical">Capturando</Badge> : <Badge level="neutral">Captura parada</Badge>}
          <Pill primary={!capturing} icon={capturing ? <Square size={15} /> : <Play size={15} />} onClick={toggle} busy={busy} disabled={!running}>
            {capturing ? 'Parar captura' : 'Iniciar captura'}
          </Pill>
        </div>
      </div>

      {live && latestGame ? (
        <LivePanel frames={game} latest={latestGame} />
      ) : (
        <Card className="u-card">
          <UHead icon={<PIcon icon={<Gamepad2 />} look={LOOKS.accent} />} title={capturing ? 'Aguardando um jogo…' : 'Captura parada'} />
          {capturing ? (
            <div className="u-msg">
              Abra um jogo: o Zeno escolhe sozinho o processo em primeiro plano que está desenhando frames. Os números aparecem aqui em poucos segundos.
            </div>
          ) : (
            <div className="u-msg">Inicie a captura para medir o FPS do jogo aberto. Ela também começa sozinha quando você mostra o overlay pelo atalho.</div>
          )}
          <div className="u-lines">
            <ULine label="Fonte dos dados" value="PresentMon (Intel, código aberto)" muted />
            <ULine label="Atualização" value={<><Timer size={12} style={{ verticalAlign: -1 }} /> 1 vez por segundo</>} muted />
          </div>
        </Card>
      )}

      <div className="mt">
        <OverlaySettings />
      </div>
      <Sessions />
    </>
  );
}
