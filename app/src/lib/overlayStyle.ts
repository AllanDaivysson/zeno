// Aparência do overlay: valores padrão e conversão para variáveis CSS (janela do overlay e prévia).
import type { CSSProperties } from 'react';
import type { OverlayStyle } from '../types';

export const DEFAULT_OVERLAY_STYLE: OverlayStyle = {
  textColor: '#F2F2F2',
  labelColor: 'auto',
  bgColor: '#0A0A10',
  bgOpacity: 62,
  scale: 100,
  shadow: true
};

const hex = /^#[0-9a-fA-F]{6}$/;

/** Junta o estilo salvo com o padrão, descartando valores inválidos. */
export function normalizeStyle(s: Partial<OverlayStyle> | null | undefined): OverlayStyle {
  const d = DEFAULT_OVERLAY_STYLE;
  const num = (v: unknown, lo: number, hi: number, def: number): number => (typeof v === 'number' && Number.isFinite(v) ? Math.min(hi, Math.max(lo, v)) : def);
  return {
    textColor: s?.textColor && hex.test(s.textColor) ? s.textColor : d.textColor,
    labelColor: s?.labelColor === 'auto' || (s?.labelColor && hex.test(s.labelColor)) ? s.labelColor : d.labelColor,
    bgColor: s?.bgColor && hex.test(s.bgColor) ? s.bgColor : d.bgColor,
    bgOpacity: num(s?.bgOpacity, 0, 100, d.bgOpacity),
    scale: num(s?.scale, 80, 160, d.scale),
    shadow: typeof s?.shadow === 'boolean' ? s.shadow : d.shadow
  };
}

export function rgba(color: string, opacityPct: number): string {
  const n = parseInt(color.slice(1), 16);
  return `rgba(${(n >> 16) & 255}, ${(n >> 8) & 255}, ${n & 255}, ${Math.round(opacityPct) / 100})`;
}

/** Variáveis CSS usadas por overlay.css e pela prévia em Ajustes. */
export function styleVars(style: OverlayStyle): CSSProperties {
  return {
    '--ov-text': style.textColor,
    '--ov-bg': rgba(style.bgColor, style.bgOpacity),
    '--ov-font': `${(13 * style.scale) / 100}px`,
    '--ov-shadow': style.shadow ? '0 0 2px rgba(0,0,0,0.95), 0 1px 2px rgba(0,0,0,0.9)' : 'none',
    ...(style.labelColor === 'auto' ? {} : { '--ov-label': style.labelColor })
  } as CSSProperties;
}
