import { ArrowDown, ArrowUp, Copy, Cpu, HardDrive, MemoryStick, MonitorCog, Network, ShieldAlert } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { CoreBars, Legend, LineChart, Sparkline, type Series } from '../components/charts';
import { AsyncView, Card, ErrorBox, LOOKS, Loading, MeterRow, PIcon, Segmented, ULine, UHead, Waiting } from '../components/ui';
import { errorMessage } from '../lib/client';
import * as f from '../lib/format';
import { useApp, useLive, useServiceData, type AsyncState } from '../state';
import type { HistoryHours, HistoryMetric, SensorFrame, SystemInfo } from '../types';

const DEFAULT_CPU_LIMIT = 90;
const DEFAULT_GPU_LIMIT = 85;

function SensorsBanner({ frame }: { frame: SensorFrame }) {
  const { toast } = useApp();
  if (frame.sensorsAvailable) return null;
  const cmd = 'winget install namazso.PawnIO';
  return (
    <div className="banner" role="status">
      <ShieldAlert size={20} />
      <div>
        <b>Temperaturas e alguns clocks estão indisponíveis</b>
        {frame.sensorsHint ?? 'O driver de sensores de baixo nível (PawnIO) não está disponível neste PC.'}
        <div className="row">
          <code>{cmd}</code>
          <button
            className="btn small"
            onClick={() =>
              navigator.clipboard.writeText(cmd).then(
                () => toast('Comando copiado.'),
                () => toast('Não foi possível copiar.', true)
              )
            }
          >
            <Copy size={13} /> Copiar comando
          </button>
          <span className="help">Depois de instalar, reinicie o Zeno.</span>
        </div>
      </div>
    </div>
  );
}

function CpuCard({ frame, info, limit }: { frame: SensorFrame; info: SystemInfo | undefined; limit: number }) {
  const c = frame.cpu;
  const tl = f.tempLevel(c.tempC, limit);
  return (
    <Card className="u-card">
      <UHead icon={<PIcon icon={<Cpu />} look={LOOKS.cpu} />} title="CPU" sub={info?.cpu.name} problem={tl === 'critical' ? `CPU acima de ${limit} °C` : null} />
      <MeterRow label="Uso" value={f.pct(c.loadPct)} pct={c.loadPct} level={f.loadLevel(c.loadPct)} />
      <MeterRow
        label="Temperatura"
        value={c.tempC == null ? 'sem leitura' : f.temp(c.tempC)}
        pct={c.tempC == null ? null : (c.tempC / 105) * 100}
        level={tl}
      />
      <div className="u-row-label" style={{ marginBottom: 6 }}>
        Carga por núcleo
      </div>
      {c.perCoreLoad.length ? <CoreBars loads={c.perCoreLoad} /> : <div className="u-msg">Sem leitura por núcleo.</div>}
      <div className="u-lines">
        <ULine label="Clock" value={f.clock(c.clockMhz)} muted={c.clockMhz == null} />
        <ULine label="Potência" value={f.watts(c.powerW)} muted={c.powerW == null} />
      </div>
    </Card>
  );
}

function GpuCard({ frame, limit }: { frame: SensorFrame; limit: number }) {
  const g = frame.gpu;
  if (!g) {
    return (
      <Card className="u-card">
        <UHead icon={<PIcon icon={<MonitorCog />} look={LOOKS.gpu} />} title="GPU" />
        <div className="u-msg">Nenhuma GPU dedicada com sensores foi encontrada.</div>
      </Card>
    );
  }
  const tl = f.tempLevel(g.tempC, limit);
  const vramPct = g.vramUsedMb != null && g.vramTotalMb ? (g.vramUsedMb / g.vramTotalMb) * 100 : null;
  return (
    <Card className="u-card">
      <UHead icon={<PIcon icon={<MonitorCog />} look={LOOKS.gpu} />} title="GPU" sub={g.name} problem={tl === 'critical' ? `GPU acima de ${limit} °C` : null} />
      <MeterRow label="Uso" value={f.pct(g.loadPct)} pct={g.loadPct} level={f.loadLevel(g.loadPct)} />
      <MeterRow
        label="Temperatura"
        value={g.tempC == null ? 'sem leitura' : f.temp(g.tempC)}
        pct={g.tempC == null ? null : (g.tempC / 105) * 100}
        level={tl}
        foot={g.hotspotC != null ? `Hotspot ${f.temp(g.hotspotC)}` : undefined}
      />
      <MeterRow
        label="VRAM"
        value={g.vramUsedMb != null ? `${f.mb(g.vramUsedMb)} de ${f.mb(g.vramTotalMb)}` : '—'}
        pct={vramPct}
        level={f.loadLevel(vramPct)}
      />
      <div className="u-lines">
        <ULine label="Clock núcleo / memória" value={`${f.mhz(g.coreClockMhz)} / ${f.mhz(g.memClockMhz)}`} />
        <ULine label="Potência" value={f.watts(g.powerW)} muted={g.powerW == null} />
        <ULine label="Ventoinha" value={f.rpm(g.fanRpm)} muted={g.fanRpm == null} />
      </div>
    </Card>
  );
}

function RamCard({ frame, info }: { frame: SensorFrame; info: SystemInfo | undefined }) {
  const r = frame.ram;
  const mods = info?.ram.modules ?? [];
  const sub = mods.length ? `${mods.length} × ${f.mb(mods[0]?.capacityMb)} · ${f.mhz(mods[0]?.speedMhz)}` : undefined;
  return (
    <Card className="u-card">
      <UHead icon={<PIcon icon={<MemoryStick />} look={LOOKS.ram} />} title="Memória RAM" sub={sub} problem={r.loadPct >= 90 ? 'Memória quase cheia' : null} />
      <MeterRow label="Em uso" value={f.pct(r.loadPct)} pct={r.loadPct} level={f.loadLevel(r.loadPct)} foot={`${f.mb(r.usedMb)} de ${f.mb(r.totalMb)}`} />
      <div className="u-lines">
        <ULine label="Livre" value={f.mb(r.totalMb - r.usedMb)} />
        <ULine label="Clock" value={r.clockMhz != null ? `${f.mhz(r.clockMhz)}` : '—'} muted={r.clockMhz == null} />
      </div>
      {r.clockMhz != null ? <div className="u-note">Clock real; a taxa efetiva DDR é o dobro ({f.num(r.clockMhz * 2, 0, 'MT/s')}).</div> : null}
    </Card>
  );
}

function DisksCard({ frame }: { frame: SensorFrame }) {
  return (
    <Card className="u-card">
      <UHead icon={<PIcon icon={<HardDrive />} look={LOOKS.disk} />} title="Discos" sub={`${frame.disks.length} unidade(s)`} />
      {frame.disks.length === 0 ? <div className="u-msg">Nenhum disco reportado.</div> : null}
      {frame.disks.map((d) => (
        <MeterRow
          key={d.name}
          label={d.name}
          value={d.usedPct != null ? `${f.pct(d.usedPct)} ocupado` : '—'}
          pct={d.usedPct}
          level={f.loadLevel(d.usedPct)}
          foot={`Atividade ${f.pct(d.activityPct)} · Temperatura ${f.temp(d.tempC)}`}
        />
      ))}
    </Card>
  );
}

function NetCard({ frames }: { frames: SensorFrame[] }) {
  const last = frames[frames.length - 1];
  const down = frames.map((x) => x.net.downKbps);
  const up = frames.map((x) => x.net.upKbps);
  return (
    <Card className="u-card">
      <UHead icon={<PIcon icon={<Network />} look={LOOKS.net} />} title="Rede" sub="Últimos 60 segundos" />
      <div className="big-row">
        <div>
          <div className="tile-label">
            <ArrowDown size={12} /> Download
          </div>
          <div className="tile-value" style={{ color: 'var(--series-down)' }}>
            {f.kbps(last?.net.downKbps)}
          </div>
        </div>
        <div style={{ textAlign: 'right' }}>
          <div className="tile-label">
            <ArrowUp size={12} /> Upload
          </div>
          <div className="tile-value" style={{ color: 'var(--series-up)' }}>
            {f.kbps(last?.net.upKbps)}
          </div>
        </div>
      </div>
      <Sparkline
        series={[
          { color: 'var(--series-down)', values: down },
          { color: 'var(--series-up)', values: up }
        ]}
      />
      <div className="u-lines">
        <ULine label="Pico de download (60 s)" value={f.kbps(down.length ? Math.max(...down) : null)} />
      </div>
    </Card>
  );
}

type Range = 'live' | HistoryHours;
const RANGES: { value: Range; label: string }[] = [
  { value: 'live', label: 'Ao vivo' },
  { value: 1, label: '1h' },
  { value: 6, label: '6h' },
  { value: 24, label: '24h' },
  { value: 168, label: '7d' }
];
const METRICS: HistoryMetric[] = ['cpuLoad', 'gpuLoad', 'ramLoad', 'cpuTemp', 'gpuTemp'];

interface ChartData {
  x: number[];
  load: Series[];
  temp: Series[];
}

function liveData(frames: SensorFrame[]): ChartData {
  const x = frames.map((fr) => Date.parse(fr.t));
  return {
    x,
    load: [
      { key: 'cpu', label: 'CPU', color: 'var(--series-cpu)', values: frames.map((fr) => fr.cpu.loadPct) },
      { key: 'gpu', label: 'GPU', color: 'var(--series-gpu)', values: frames.map((fr) => fr.gpu?.loadPct ?? null) },
      { key: 'ram', label: 'RAM', color: 'var(--series-ram)', values: frames.map((fr) => fr.ram.loadPct) }
    ],
    temp: [
      { key: 'cpu', label: 'CPU', color: 'var(--series-cpu)', values: frames.map((fr) => fr.cpu.tempC) },
      { key: 'gpu', label: 'GPU', color: 'var(--series-gpu)', values: frames.map((fr) => fr.gpu?.tempC ?? null) }
    ]
  };
}

/** Junta as séries de histórico (cada métrica pode ter timestamps próprios) num eixo comum. */
function historyData(points: Record<HistoryMetric, { t: string; v: number }[]>): ChartData {
  const times = new Set<number>();
  const maps = {} as Record<HistoryMetric, Map<number, number>>;
  for (const m of METRICS) {
    maps[m] = new Map();
    for (const p of points[m]) {
      const t = Date.parse(p.t);
      if (Number.isNaN(t)) continue;
      times.add(t);
      maps[m].set(t, p.v);
    }
  }
  const x = [...times].sort((a, b) => a - b);
  const vals = (m: HistoryMetric): (number | null)[] => x.map((t) => maps[m].get(t) ?? null);
  return {
    x,
    load: [
      { key: 'cpu', label: 'CPU', color: 'var(--series-cpu)', values: vals('cpuLoad') },
      { key: 'gpu', label: 'GPU', color: 'var(--series-gpu)', values: vals('gpuLoad') },
      { key: 'ram', label: 'RAM', color: 'var(--series-ram)', values: vals('ramLoad') }
    ],
    temp: [
      { key: 'cpu', label: 'CPU', color: 'var(--series-cpu)', values: vals('cpuTemp') },
      { key: 'gpu', label: 'GPU', color: 'var(--series-gpu)', values: vals('gpuTemp') }
    ]
  };
}

function Charts({ frames }: { frames: SensorFrame[] }) {
  const { client, running, settings, setTab } = useApp();
  const [range, setRange] = useState<Range>('live');
  const [hist, setHist] = useState<{ range: HistoryHours; data: ChartData } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [nonce, setNonce] = useState(0);

  useEffect(() => {
    if (range === 'live' || !running) return;
    let cancelled = false;
    setLoading(true);
    setError(null);
    Promise.all(METRICS.map((metric) => client.request('sensors.history', { metric, hours: range })))
      .then((res) => {
        if (cancelled) return;
        const points = Object.fromEntries(METRICS.map((m, i) => [m, res[i]?.points ?? []])) as Record<HistoryMetric, { t: string; v: number }[]>;
        setHist({ range, data: historyData(points) });
        setLoading(false);
      })
      .catch((e: unknown) => {
        if (cancelled) return;
        setError(errorMessage(e));
        setLoading(false);
      });
    return () => {
      cancelled = true;
    };
  }, [client, running, range, nonce]);

  const live = useMemo(() => liveData(frames), [frames]);
  const data = range === 'live' ? live : hist?.range === range ? hist.data : null;
  const xFormat = range === 'live' ? (t: number) => new Date(t).toLocaleTimeString('pt-BR', { minute: '2-digit', second: '2-digit' }) : range === 168 ? (t: number) => new Date(t).toLocaleDateString('pt-BR', { day: '2-digit', month: '2-digit' }) : (t: number) => f.hm(new Date(t));
  const tipTitle = (t: number): string => new Date(t).toLocaleString('pt-BR', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', second: range === 'live' ? '2-digit' : undefined });
  const last = frames[frames.length - 1];

  let body: React.ReactNode;
  if (range !== 'live' && settings && !settings.historyEnabled) {
    body = (
      <div className="chart-empty">
        <span>
          O histórico está desligado.{' '}
          <button className="btn small" onClick={() => setTab('ajustes')}>
            Ativar em Ajustes
          </button>
        </span>
      </div>
    );
  } else if (range !== 'live' && error) {
    body = <ErrorBox message={error} onRetry={() => setNonce((n) => n + 1)} />;
  } else if (range !== 'live' && !running) {
    body = <Waiting />;
  } else if (!data || (range !== 'live' && loading)) {
    body = <Loading text="Carregando histórico…" />;
  } else {
    const empty = range === 'live' ? 'Coletando leituras…' : 'Ainda não há histórico neste período. O Zeno grava uma amostra a cada 10 segundos.';
    body = (
      <div className="grid two">
        <div>
          <h3>Uso (%)</h3>
          <Legend
            items={[
              { label: 'CPU', color: 'var(--series-cpu)', value: range === 'live' ? f.pct(last?.cpu.loadPct) : undefined },
              { label: 'GPU', color: 'var(--series-gpu)', value: range === 'live' ? f.pct(last?.gpu?.loadPct) : undefined },
              { label: 'RAM', color: 'var(--series-ram)', value: range === 'live' ? f.pct(last?.ram.loadPct) : undefined }
            ]}
          />
          <LineChart series={data.load} x={data.x} xFormat={xFormat} tooltipTitle={tipTitle} yFormat={(v) => `${Math.round(v)}%`} yMax={100} empty={empty} />
        </div>
        <div>
          <h3>Temperatura (°C)</h3>
          <Legend
            items={[
              { label: 'CPU', color: 'var(--series-cpu)', value: range === 'live' ? f.temp(last?.cpu.tempC) : undefined },
              { label: 'GPU', color: 'var(--series-gpu)', value: range === 'live' ? f.temp(last?.gpu?.tempC) : undefined }
            ]}
          />
          <LineChart
            series={data.temp}
            x={data.x}
            xFormat={xFormat}
            tooltipTitle={tipTitle}
            yFormat={(v) => `${Math.round(v)}°`}
            empty={last && !last.sensorsAvailable && range === 'live' ? 'Temperaturas indisponíveis (veja o aviso acima).' : empty}
          />
        </div>
      </div>
    );
  }

  return (
    <Card className="chart mt">
      <div className="card-head">
        <h2>{range === 'live' ? 'Últimos 60 segundos' : 'Histórico'}</h2>
        <Segmented options={RANGES} value={range} onChange={setRange} label="Período do gráfico" />
      </div>
      {body}
      {range !== 'live' && data ? <p className="note">Médias agregadas; períodos sem o Zeno rodando aparecem como lacunas.</p> : null}
    </Card>
  );
}

function InfoStrip({ info }: { info: AsyncState<SystemInfo> }) {
  const [now, setNow] = useState(Date.now());
  const [fetchedAt, setFetchedAt] = useState(Date.now());
  useEffect(() => {
    if (info.data) setFetchedAt(Date.now());
  }, [info.data]);
  useEffect(() => {
    const t = setInterval(() => setNow(Date.now()), 30_000);
    return () => clearInterval(t);
  }, []);
  return (
    <div className="mt">
      <AsyncView state={info} loadingText="Lendo informações do sistema…">
        {(s) => {
          const gpu = s.gpus[0];
          const ramSpeed = s.ram.modules[0]?.speedMhz;
          const items: [string, string, string?][] = [
            ['Processador', s.cpu.name, `${s.cpu.cores} núcleos · ${s.cpu.threads} threads · ${f.clock(s.cpu.baseClockMhz)}`],
            ['Placa de vídeo', gpu?.name ?? '—', gpu ? `${gpu.vramMb != null ? `${f.mb(gpu.vramMb)} · ` : ''}driver ${gpu.driverVersion}` : undefined],
            ['Memória', f.mb(s.ram.totalMb), s.ram.modules.length ? `${s.ram.modules.length} módulo(s)${ramSpeed ? ` · ${f.mhz(ramSpeed)}` : ''}` : undefined],
            ['Placa-mãe', `${s.motherboard.manufacturer} ${s.motherboard.product}`.trim() || '—', s.motherboard.biosVersion ? `BIOS ${s.motherboard.biosVersion}` : undefined],
            ['Plano de energia', s.powerPlan || '—', `${s.os} · build ${s.osBuild}`],
            ['Ligado há', f.duration(s.uptimeSec + (now - fetchedAt) / 1000), s.hostname]
          ];
          return (
            <div className="info">
              {items.map(([k, v, alt]) => (
                <Card key={k}>
                  <div className="info-label">{k}</div>
                  <div className="info-value" title={v}>
                    {v}
                  </div>
                  {alt ? (
                    <div className="info-alt" title={alt}>
                      {alt}
                    </div>
                  ) : null}
                </Card>
              ))}
            </div>
          );
        }}
      </AsyncView>
    </div>
  );
}

export function Dashboard() {
  const { settings, running } = useApp();
  const { sensors, latest } = useLive();
  const info = useServiceData((c) => c.request('system.info'), []);
  const cpuLimit = settings?.alerts.cpuTempLimit ?? DEFAULT_CPU_LIMIT;
  const gpuLimit = settings?.alerts.gpuTempLimit ?? DEFAULT_GPU_LIMIT;

  return (
    <>
      <div className="page-head">
        <div>
          <h1>Painel</h1>
          <div className="sub">Leituras dos sensores em tempo real, atualizadas a cada segundo.</div>
        </div>
      </div>
      {latest ? <SensorsBanner frame={latest} /> : null}
      {latest ? (
        <div className="grid usage">
          <CpuCard frame={latest} info={info.data} limit={cpuLimit} />
          <GpuCard frame={latest} limit={gpuLimit} />
          <RamCard frame={latest} info={info.data} />
          <DisksCard frame={latest} />
          <NetCard frames={sensors} />
        </div>
      ) : (
        <Card>{running ? <Loading text="Aguardando a primeira leitura dos sensores…" /> : <Waiting />}</Card>
      )}
      <Charts frames={sensors} />
      <InfoStrip info={info} />
    </>
  );
}
