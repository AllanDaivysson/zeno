// Janela de overlay (label `overlay`): só escuta eventos; não faz requisições ao serviço.
import { StrictMode, useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { getHost } from '../lib/host';
import * as f from '../lib/format';
import { normalizeStyle, styleVars } from '../lib/overlayStyle';
import type { GameFrame, OverlayConfig, SensorFrame } from '../types';
import './overlay.css';

const STALE_MS = 3000;
const DEFAULT_CONFIG: OverlayConfig = { hotkey: 'Shift+F10', position: 'top-left', items: ['fps', 'frametime', 'cpu', 'gpu', 'temps'], useRtss: false, rtssRunning: false };

interface Frames {
  game: GameFrame | null;
  gameAt: number;
  sensors: SensorFrame | null;
}

function Row({ k, cls, children }: { k: string; cls: string; children: React.ReactNode }) {
  return (
    <div className={`ov-row ${cls === 'k-fps' ? 'ov-fps' : ''}`}>
      <span className={`ov-k ${cls}`}>{k}</span>
      {children}
    </div>
  );
}

function V({ v, u, hot }: { v: string; u?: string; hot?: boolean }) {
  return (
    <span className={`ov-v${hot ? ' hot' : ''}`}>
      {v}
      {u && v !== f.DASH ? <span className="ov-u">{u}</span> : null}
    </span>
  );
}

function Overlay({ config, frames, now }: { config: OverlayConfig; frames: Frames; now: number }) {
  const items = new Set(config.items);
  const game = frames.game && now - frames.gameAt < STALE_MS ? frames.game : null;
  const s = frames.sensors;
  const cpuLoad = game?.cpuLoadPct ?? s?.cpu.loadPct ?? null;
  const cpuTemp = game?.cpuTempC ?? s?.cpu.tempC ?? null;
  const cpuClock = game?.cpuClockMhz ?? s?.cpu.clockMhz ?? null;
  const gpuLoad = game?.gpuLoadPct ?? s?.gpu?.loadPct ?? null;
  const gpuTemp = game?.gpuTempC ?? s?.gpu?.tempC ?? null;
  const gpuClock = game?.gpuCoreClockMhz ?? s?.gpu?.coreClockMhz ?? null;
  const ram = game?.ramUsedMb ?? s?.ram.usedMb ?? null;
  const vram = game?.vramUsedMb ?? s?.gpu?.vramUsedMb ?? null;
  const showCpu = items.has('cpu') || items.has('temps') || items.has('clocks');
  const showGpu = items.has('gpu') || items.has('temps') || items.has('clocks');
  const [v, h] = config.position.split('-');

  return (
    <div className="ov-root" data-v={v} data-h={h} data-label={normalizeStyle(config.style).labelColor === 'auto' ? 'auto' : 'fixed'} style={styleVars(normalizeStyle(config.style))}>
      <div className="ov-panel">
        {items.has('fps') ? (
          <Row k="FPS" cls="k-fps">
            {game ? (
              <>
                <V v={f.fps(game.fps)} />
                <span className="ov-dim">1% {f.fps(game.fps1Low)} · 0,1% {f.fps(game.fps01Low)}</span>
              </>
            ) : (
              <span className="ov-dim">aguardando jogo…</span>
            )}
          </Row>
        ) : null}
        {items.has('frametime') && game ? (
          <Row k="FT" cls="k-ft">
            <V v={f.num(game.frameTimeMs, 1)} u="ms" />
          </Row>
        ) : null}
        {showCpu ? (
          <Row k="CPU" cls="k-cpu">
            {items.has('cpu') ? <V v={f.num(cpuLoad, 0)} u="%" /> : null}
            {items.has('temps') ? <V v={f.num(cpuTemp, 0)} u="°C" hot={cpuTemp != null && cpuTemp >= 90} /> : null}
            {items.has('clocks') ? <V v={f.num(cpuClock, 0)} u="MHz" /> : null}
          </Row>
        ) : null}
        {showGpu ? (
          <Row k="GPU" cls="k-gpu">
            {items.has('gpu') ? <V v={f.num(gpuLoad, 0)} u="%" /> : null}
            {items.has('temps') ? <V v={f.num(gpuTemp, 0)} u="°C" hot={gpuTemp != null && gpuTemp >= 85} /> : null}
            {items.has('clocks') ? <V v={f.num(gpuClock, 0)} u="MHz" /> : null}
          </Row>
        ) : null}
        {items.has('ram') ? (
          <Row k="RAM" cls="k-ram">
            <V v={f.mb(ram)} />
          </Row>
        ) : null}
        {items.has('vram') ? (
          <Row k="VRAM" cls="k-vram">
            <V v={f.mb(vram)} />
          </Row>
        ) : null}
      </div>
    </div>
  );
}

function OverlayApp() {
  const [config, setConfig] = useState<OverlayConfig>(DEFAULT_CONFIG);
  const [frames, setFrames] = useState<Frames>({ game: null, gameAt: 0, sensors: null });
  const [now, setNow] = useState(Date.now());

  useEffect(() => {
    let disposed = false;
    const offs: (() => void)[] = [];
    void getHost().then(async (host) => {
      host.overlayGetConfig().then((c) => !disposed && setConfig(c), () => undefined);
      const subs = await Promise.all([
        host.onOverlayConfig((c) => setConfig(c)),
        host.onMessage((raw) => {
          const msg = raw as { event?: string; data?: unknown };
          if (msg.event === 'game') setFrames((p) => ({ ...p, game: msg.data as GameFrame, gameAt: Date.now() }));
          else if (msg.event === 'sensors') setFrames((p) => ({ ...p, sensors: msg.data as SensorFrame }));
        })
      ]);
      if (disposed) subs.forEach((u) => u());
      else offs.push(...subs);
    });
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => {
      disposed = true;
      clearInterval(t);
      offs.forEach((u) => u());
    };
  }, []);

  return <Overlay config={config} frames={frames} now={now} />;
}

const root = document.getElementById('overlay-root');
if (root) {
  createRoot(root).render(
    <StrictMode>
      <OverlayApp />
    </StrictMode>
  );
}
