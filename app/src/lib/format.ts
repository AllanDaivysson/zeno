// Formatação pt-BR. Qualquer valor ausente (null/undefined/NaN) vira "—".

export const DASH = '—';

type Num = number | null | undefined;

function ok(v: Num): v is number {
  return typeof v === 'number' && Number.isFinite(v);
}

const nfCache = new Map<number, Intl.NumberFormat>();
function nf(digits: number): Intl.NumberFormat {
  let f = nfCache.get(digits);
  if (!f) {
    f = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: digits, maximumFractionDigits: digits });
    nfCache.set(digits, f);
  }
  return f;
}

/** Número com casas decimais fixas e unidade opcional ("1.234,5 MHz"). */
export function num(v: Num, digits = 0, unit = ''): string {
  if (!ok(v)) return DASH;
  const s = nf(digits).format(v);
  return unit ? `${s} ${unit}` : s;
}

export const pct = (v: Num, digits = 0): string => (ok(v) ? `${nf(digits).format(v)}%` : DASH);
export const temp = (v: Num): string => num(v, 0, '°C');
export const watts = (v: Num): string => num(v, ok(v) && v < 10 ? 1 : 0, 'W');
/** Ventoinha: 0 RPM é leitura real (GPUs com modo zero-RPM param a ventoinha em repouso). */
export const rpm = (v: Num): string => (v === 0 ? '0 RPM (parado)' : num(v, 0, 'RPM'));
export const fps = (v: Num): string => num(v, 0);
export const ms = (v: Num): string => num(v, 1, 'ms');

/** Clock: abaixo de 1000 MHz mostra MHz; acima, GHz com 2 casas. */
export function clock(mhz: Num): string {
  if (!ok(mhz)) return DASH;
  return mhz >= 1000 ? num(mhz / 1000, 2, 'GHz') : num(mhz, 0, 'MHz');
}

export const mhz = (v: Num): string => num(v, 0, 'MHz');

/** Megabytes -> "512 MB" / "7,8 GB". */
export function mb(v: Num): string {
  if (!ok(v)) return DASH;
  if (Math.abs(v) >= 1024) return num(v / 1024, v / 1024 >= 100 ? 0 : 1, 'GB');
  return num(v, 0, 'MB');
}

export function gb(v: Num): string {
  if (!ok(v)) return DASH;
  if (v >= 1000) return num(v / 1000, 1, 'TB');
  return num(v, 0, 'GB');
}

/** Kilobits por segundo -> "850 kb/s" / "12,4 Mb/s". */
export function kbps(v: Num): string {
  if (!ok(v)) return DASH;
  if (v >= 1000) return num(v / 1000, v >= 100_000 ? 0 : 1, 'Mb/s');
  return num(v, 0, 'kb/s');
}

/** Duração em segundos -> "45 s", "12 min", "1 h 05 min", "3 d 4 h". */
export function duration(sec: Num): string {
  if (!ok(sec) || sec < 0) return DASH;
  const s = Math.floor(sec);
  if (s < 60) return `${s} s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m} min`;
  const h = Math.floor(m / 60);
  if (h < 24) return `${h} h ${String(m % 60).padStart(2, '0')} min`;
  const d = Math.floor(h / 24);
  return `${d} d ${h % 24} h`;
}

function parseDate(iso: string | null | undefined): Date | null {
  if (!iso) return null;
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? null : d;
}

export function dateTime(iso: string | null | undefined): string {
  const d = parseDate(iso);
  if (!d) return DASH;
  return d.toLocaleString('pt-BR', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' });
}

export function dateOnly(iso: string | null | undefined): string {
  const d = parseDate(iso);
  if (!d) return DASH;
  // Datas de calendário (ex.: data do driver) vêm como meia-noite UTC: exibir em UTC evita
  // mostrar o dia anterior em fusos negativos.
  return d.toLocaleDateString('pt-BR', { day: '2-digit', month: '2-digit', year: 'numeric', timeZone: 'UTC' });
}

export function hm(iso: string | Date | null | undefined): string {
  const d = iso instanceof Date ? iso : parseDate(iso);
  if (!d) return DASH;
  return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
}

export function timeAgo(iso: string | null | undefined, now = Date.now()): string {
  const d = parseDate(iso);
  if (!d) return DASH;
  const s = Math.round((now - d.getTime()) / 1000);
  if (s < 60) return 'agora';
  if (s < 3600) return `há ${Math.round(s / 60)} min`;
  if (s < 86400) return `há ${Math.round(s / 3600)} h`;
  return `há ${Math.round(s / 86400)} d`;
}

export type Level = 'good' | 'warning' | 'critical';

/** Nível pela carga (%): 90+ crítico, 75+ atenção. */
export function loadLevel(v: Num): Level {
  if (!ok(v)) return 'good';
  return v >= 90 ? 'critical' : v >= 75 ? 'warning' : 'good';
}

/** Nível pela temperatura em relação ao limite: >= limite crítico, >= limite-10 atenção. */
export function tempLevel(v: Num, limit: number): Level {
  if (!ok(v)) return 'good';
  return v >= limit ? 'critical' : v >= limit - 10 ? 'warning' : 'good';
}

export const clamp = (v: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, v));

/** Converte um KeyboardEvent num atalho no formato aceito pelo plugin global-shortcut ("Ctrl+Shift+F10"). */
export function hotkeyFromEvent(e: { key: string; code: string; ctrlKey: boolean; altKey: boolean; shiftKey: boolean; metaKey: boolean }): string | null {
  const modifierCodes = ['ShiftLeft', 'ShiftRight', 'ControlLeft', 'ControlRight', 'AltLeft', 'AltRight', 'MetaLeft', 'MetaRight'];
  if (modifierCodes.includes(e.code) || ['Shift', 'Control', 'Alt', 'Meta'].includes(e.key)) return null;
  let key = e.code;
  if (/^Key[A-Z]$/.test(key)) key = key.slice(3);
  else if (/^Digit[0-9]$/.test(key)) key = key.slice(5);
  if (!key) return null;
  const isFn = /^F([1-9]|1[0-9]|2[0-4])$/.test(key);
  const mods: string[] = [];
  if (e.ctrlKey) mods.push('Ctrl');
  if (e.altKey) mods.push('Alt');
  if (e.shiftKey) mods.push('Shift');
  if (e.metaKey) mods.push('Super');
  // Sem modificador, só teclas de função (evita capturar letras usadas em jogos).
  if (!mods.length && !isFn) return null;
  return [...mods, key].join('+');
}
