// Gráficos SVG leves (linhas finas, grade suave e tooltip), no estilo do LimiteIA.
import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react';

export interface Series {
  key: string;
  label: string;
  color: string;
  values: (number | null)[];
}

function niceStep(raw: number): number {
  const pow = 10 ** Math.floor(Math.log10(raw || 1));
  const n = raw / pow;
  return (n <= 1 ? 1 : n <= 2 ? 2 : n <= 5 ? 5 : 10) * pow;
}

function useWidth<T extends HTMLElement>(key: unknown): [React.RefObject<T>, number] {
  const ref = useRef<T>(null);
  const [w, setW] = useState(600);
  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    const ro = new ResizeObserver((entries) => {
      const cw = entries[0]?.contentRect.width;
      if (cw && cw > 0) setW(Math.round(cw));
    });
    ro.observe(el);
    return () => ro.disconnect();
  }, [key]);
  return [ref, w];
}

/** Quebra a linha onde há null (sem dado não é desenhado como zero). */
function pathFor(values: (number | null)[], xs: number[], y: (v: number) => number): string {
  let d = '';
  let pen = false;
  values.forEach((v, i) => {
    const x = xs[i];
    if (v == null || !Number.isFinite(v) || x === undefined) {
      pen = false;
      return;
    }
    d += `${pen ? 'L' : 'M'}${x.toFixed(1)},${y(v).toFixed(1)}`;
    pen = true;
  });
  return d;
}

export function LineChart({
  series,
  x,
  xFormat,
  yFormat,
  yMax,
  height = 200,
  empty = 'Sem dados ainda.',
  tooltipTitle
}: {
  series: Series[];
  x: number[];
  xFormat: (x: number) => string;
  yFormat: (v: number) => string;
  /** fixa o topo (ex. 100 para %); senão calcula pelo máximo */
  yMax?: number;
  height?: number;
  empty?: ReactNode;
  tooltipTitle?: (x: number) => string;
}) {
  const hasData = x.length > 1 && series.some((s) => s.values.some((v) => v != null && Number.isFinite(v)));
  const [ref, width] = useWidth<HTMLDivElement>(hasData);
  const [hover, setHover] = useState<number | null>(null);
  const W = Math.max(320, width);
  const H = height;
  const padL = 44;
  const padR = 8;
  const padT = 8;
  const padB = 22;
  const plotW = W - padL - padR;
  const plotH = H - padT - padB;

  const geo = useMemo(() => {
    let max = 0;
    for (const s of series) for (const v of s.values) if (v != null && Number.isFinite(v) && v > max) max = v;
    const step = yMax != null ? niceStep(yMax / 4) : niceStep(Math.max(max, 1) / 3);
    const top = yMax != null ? Math.max(yMax, Math.ceil(max / step) * step) : Math.max(step, Math.ceil((max * 1.08) / step) * step);
    const x0 = x[0] ?? 0;
    const x1 = x[x.length - 1] ?? 1;
    const span = x1 - x0 || 1;
    const xs = x.map((v) => padL + ((v - x0) / span) * plotW);
    const y = (v: number): number => padT + plotH - (Math.min(v, top) / top) * plotH;
    const ticks: number[] = [];
    for (let v = 0; v <= top + 1e-9; v += step) ticks.push(v);
    return { top, xs, y, ticks, x0, span };
  }, [series, x, yMax, plotW, plotH]);

  if (!hasData) {
    return (
      <div className="chart" ref={ref}>
        <div className="chart-empty" style={{ height: H }}>
          {empty}
        </div>
      </div>
    );
  }

  const labelCount = Math.max(2, Math.min(6, Math.floor(plotW / 110)));
  const xLabels = Array.from({ length: labelCount }, (_, i) => geo.x0 + (geo.span * i) / (labelCount - 1));

  const onMove = (e: React.MouseEvent<SVGRectElement>): void => {
    const rect = e.currentTarget.getBoundingClientRect();
    const px = ((e.clientX - rect.left) / rect.width) * plotW + padL;
    let best = 0;
    let bestD = Infinity;
    geo.xs.forEach((xx, i) => {
      const d = Math.abs(xx - px);
      if (d < bestD) {
        bestD = d;
        best = i;
      }
    });
    setHover(best);
  };

  const hx = hover != null ? geo.xs[hover] : undefined;
  const tipLeft = hx != null ? (hx / W) * width : 0;

  return (
    <div className="chart" ref={ref}>
      <div className="chart-wrap">
        <svg viewBox={`0 0 ${W} ${H}`} style={{ height: H }} role="img" aria-label={series.map((s) => s.label).join(', ')}>
          {geo.ticks.map((v) => (
            <g key={v}>
              <line className={v === 0 ? 'baseline' : 'gridline'} x1={padL} x2={W - padR} y1={geo.y(v)} y2={geo.y(v)} />
              <text x={padL - 8} y={geo.y(v) + 4} textAnchor="end">
                {yFormat(v)}
              </text>
            </g>
          ))}
          {xLabels.map((v, i) => (
            <text key={i} x={padL + ((v - geo.x0) / geo.span) * plotW} y={H - 5} textAnchor={i === 0 ? 'start' : i === labelCount - 1 ? 'end' : 'middle'}>
              {xFormat(v)}
            </text>
          ))}
          {series.map((s) => (
            <path key={s.key} className="series" d={pathFor(s.values, geo.xs, geo.y)} stroke={s.color} />
          ))}
          {hx != null ? <line className="cursor" x1={hx} x2={hx} y1={padT} y2={padT + plotH} /> : null}
          {hover != null
            ? series.map((s) => {
                const v = s.values[hover];
                return v != null && Number.isFinite(v) && hx != null ? <circle key={s.key} cx={hx} cy={geo.y(v)} r={3.5} fill={s.color} stroke="var(--surface-1)" strokeWidth={1.5} /> : null;
              })
            : null}
          <rect x={padL} y={padT} width={plotW} height={plotH} fill="transparent" onMouseMove={onMove} onMouseLeave={() => setHover(null)} />
        </svg>
        {hover != null && x[hover] !== undefined ? (
          <div className="tooltip" style={{ left: Math.min(Math.max(0, tipLeft + 12), width - 170), top: 0 }}>
            <b>{(tooltipTitle ?? xFormat)(x[hover] ?? 0)}</b>
            {series.map((s) => {
              const v = s.values[hover];
              return (
                <div className="row" key={s.key}>
                  <span>
                    <span className="swatch" style={{ background: s.color }} />
                    {s.label}
                  </span>
                  <span>{v != null && Number.isFinite(v) ? yFormat(v) : '—'}</span>
                </div>
              );
            })}
          </div>
        ) : null}
      </div>
    </div>
  );
}

export function Legend({ items }: { items: { label: string; color: string; value?: string }[] }) {
  return (
    <div className="legend">
      {items.map((i) => (
        <span key={i.label}>
          <span className="swatch" style={{ background: i.color }} />
          {i.label}
          {i.value !== undefined ? <b>{i.value}</b> : null}
        </span>
      ))}
    </div>
  );
}

/** Mini-gráfico de barras com a carga de cada núcleo. */
export function CoreBars({ loads }: { loads: number[] }) {
  if (!loads.length) return null;
  return (
    <div className="cores" role="img" aria-label={`Carga por núcleo: ${loads.map((l) => `${Math.round(l)}%`).join(', ')}`}>
      {loads.map((l, i) => (
        <div className="core" key={i} title={`Núcleo ${i + 1}: ${Math.round(l)}%`}>
          <i style={{ height: `${Math.max(2, Math.min(100, l))}%` }} />
        </div>
      ))}
    </div>
  );
}

/** Linha fina sem eixos (ex.: rede nos últimos 60s). */
export function Sparkline({ series, height = 46 }: { series: { color: string; values: (number | null)[] }[]; height?: number }) {
  const n = Math.max(0, ...series.map((s) => s.values.length));
  if (n < 2) return <svg className="spark" style={{ height }} aria-hidden="true" />;
  const W = 300;
  let max = 1;
  for (const s of series) for (const v of s.values) if (v != null && v > max) max = v;
  const xs = Array.from({ length: n }, (_, i) => (i / (n - 1)) * W);
  const y = (v: number): number => height - 2 - (v / max) * (height - 6);
  return (
    <svg className="spark" viewBox={`0 0 ${W} ${height}`} preserveAspectRatio="none" style={{ height }} aria-hidden="true">
      {series.map((s, i) => (
        <path key={i} d={pathFor(s.values, xs, y)} fill="none" stroke={s.color} strokeWidth={1.8} vectorEffect="non-scaling-stroke" strokeLinejoin="round" />
      ))}
    </svg>
  );
}
