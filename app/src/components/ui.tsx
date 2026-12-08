// Componentes visuais básicos (mesma linguagem do LimiteIA).
import { AlertTriangle, Loader2, RotateCw } from 'lucide-react';
import type { ButtonHTMLAttributes, ReactNode } from 'react';
import { clamp, type Level } from '../lib/format';

export function Card({ children, className = '', style }: { children: ReactNode; className?: string; style?: React.CSSProperties }) {
  return (
    <section className={`card ${className}`} style={style}>
      {children}
    </section>
  );
}

export interface IconLook {
  color: string;
  tint: string;
}

export const LOOKS = {
  cpu: { color: 'var(--series-cpu)', tint: 'rgba(109,92,232,0.13)' },
  gpu: { color: 'var(--series-gpu)', tint: 'rgba(217,119,87,0.14)' },
  ram: { color: 'var(--series-ram)', tint: 'rgba(16,163,127,0.13)' },
  disk: { color: '#5e8fd6', tint: 'rgba(94,143,214,0.14)' },
  net: { color: 'var(--series-down)', tint: 'rgba(100,103,242,0.13)' },
  accent: { color: 'var(--accent)', tint: 'var(--accent-soft)' }
} satisfies Record<string, IconLook>;

export function PIcon({ icon, look, size = 38 }: { icon: ReactNode; look: IconLook; size?: number }) {
  return (
    <span className="p-icon" style={{ width: size, height: size, borderRadius: Math.round(size * 0.29), background: look.tint, color: look.color }}>
      {icon}
    </span>
  );
}

export function UHead({ icon, title, sub, problem }: { icon: ReactNode; title: string; sub?: string; problem?: string | null }) {
  return (
    <div className="u-head">
      {icon}
      <div className="u-title">
        <h2 title={title}>{title}</h2>
        {sub ? (
          <div className="sub" title={sub}>
            {sub}
          </div>
        ) : null}
      </div>
      {problem ? (
        <span className="u-status warn" title={problem} role="img" aria-label={`Atenção: ${problem}`}>
          <AlertTriangle size={16} strokeWidth={2.2} />
        </span>
      ) : null}
    </div>
  );
}

/** Linha com rótulo, valor em texto e barra fina. `pct` null = sem dado (barra vazia). */
export function MeterRow({ label, value, pct, level, foot }: { label: string; value: string; pct: number | null | undefined; level: Level; foot?: ReactNode }) {
  const has = typeof pct === 'number' && Number.isFinite(pct);
  const w = has ? clamp(pct, 0, 100) : 0;
  const lvl = has ? level : 'none';
  return (
    <div className="u-row">
      <div className="u-row-top">
        <span className="u-row-label">{label}</span>
        <span className="u-row-value" data-level={lvl}>
          {value}
        </span>
      </div>
      <div className="u-bar" data-level={lvl} role="meter" aria-valuemin={0} aria-valuemax={100} aria-valuenow={has ? Math.round(w) : undefined} aria-label={label}>
        <i style={{ width: `${w}%` }} />
      </div>
      {foot ? <div className="u-row-foot">{foot}</div> : null}
    </div>
  );
}

export function ULine({ label, value, muted }: { label: string; value: ReactNode; muted?: boolean }) {
  return (
    <div className="u-line">
      <span>{label}</span>
      <b className={muted ? 'muted' : undefined}>{value}</b>
    </div>
  );
}

export function Badge({ level, children }: { level: 'good' | 'warning' | 'critical' | 'accent' | 'neutral'; children: ReactNode }) {
  return <span className={`badge ${level}`}>{children}</span>;
}

export function Pill({ icon, children, busy, primary, className = '', ...rest }: ButtonHTMLAttributes<HTMLButtonElement> & { icon?: ReactNode; busy?: boolean; primary?: boolean }) {
  return (
    <button type="button" className={`pill${primary ? ' primary' : ''} ${className}`} aria-busy={busy ? 'true' : undefined} {...rest}>
      {icon}
      {children ? <span>{children}</span> : null}
    </button>
  );
}

export function Btn({ children, variant, small, busy, className = '', ...rest }: ButtonHTMLAttributes<HTMLButtonElement> & { variant?: 'primary' | 'danger' | 'danger-solid'; small?: boolean; busy?: boolean }) {
  return (
    <button type="button" className={`btn${variant ? ` ${variant}` : ''}${small ? ' small' : ''} ${className}`} aria-busy={busy ? 'true' : undefined} {...rest}>
      {busy ? <Loader2 size={14} className="spin" /> : null}
      {children}
    </button>
  );
}

export function Switch({ checked, onChange, disabled, label }: { checked: boolean; onChange: (v: boolean) => void; disabled?: boolean; label: string }) {
  return (
    <label className="switch">
      <input type="checkbox" role="switch" checked={checked} disabled={disabled} onChange={(e) => onChange(e.target.checked)} aria-label={label} />
    </label>
  );
}

export function Segmented<T extends string | number>({ options, value, onChange, label }: { options: { value: T; label: string }[]; value: T; onChange: (v: T) => void; label: string }) {
  return (
    <div className="seg" role="group" aria-label={label}>
      {options.map((o) => (
        <button key={String(o.value)} type="button" aria-pressed={o.value === value} onClick={() => onChange(o.value)}>
          {o.label}
        </button>
      ))}
    </div>
  );
}

export function Loading({ text = 'Carregando…' }: { text?: string }) {
  return (
    <div className="loading" role="status">
      <Loader2 size={16} className="spin" />
      {text}
    </div>
  );
}

export function ErrorBox({ message, onRetry }: { message: string; onRetry?: () => void }) {
  return (
    <div className="error" role="alert">
      <span>{message}</span>
      {onRetry ? (
        <Btn small onClick={onRetry}>
          <RotateCw size={13} /> Tentar de novo
        </Btn>
      ) : null}
    </div>
  );
}

export function Empty({ icon, title, children, tone }: { icon: ReactNode; title: string; children?: ReactNode; tone?: 'good' }) {
  return (
    <div className="empty">
      <span className={`empty-icon${tone ? ` ${tone}` : ''}`}>{icon}</span>
      <b>{title}</b>
      {children ? <div>{children}</div> : null}
    </div>
  );
}

/** Mensagem padrão enquanto o serviço está reiniciando/indisponível. */
export function Waiting() {
  return <Loading text="Aguardando o serviço do Zeno…" />;
}

/**
 * Renderiza os estados de uma carga assíncrona: carregando, erro (com retry), aguardando serviço,
 * ou o conteúdo.
 */
export function AsyncView<T>({ state, children, loadingText }: { state: { data: T | undefined; error: string | null; loading: boolean; waiting: boolean; reload: () => void }; children: (data: T) => ReactNode; loadingText?: string }) {
  if (state.data !== undefined && !state.error) return <>{children(state.data)}</>;
  if (state.error) return <ErrorBox message={state.error} onRetry={state.reload} />;
  if (state.waiting) return <Waiting />;
  return <Loading text={loadingText} />;
}
