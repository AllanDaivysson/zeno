// Lógica não visual das telas da v2: saúde de disco, ordenação de versões de driver,
// normalização de listas e rótulos.
import type { ActionRecord, DiskHealth, GpuDriverVersion, PingResult, StartupItem } from '../types';
import { DASH, num } from './format';

/**
 * O SPEC define alguns métodos como "→ T[]"; aceita também `{ <chave>: T[] }` para não quebrar se
 * o serviço embrulhar a lista num objeto.
 */
export function listOf<T>(v: unknown, key: string): T[] {
  if (Array.isArray(v)) return v as T[];
  if (v && typeof v === 'object') {
    const inner = (v as Record<string, unknown>)[key];
    if (Array.isArray(inner)) return inner as T[];
  }
  return [];
}

// ---------- saúde de disco ----------

export type HealthLevel = 'good' | 'warning' | 'critical' | 'neutral';

const ok = (v: number | null | undefined): v is number => typeof v === 'number' && Number.isFinite(v);

/** Nível geral do disco: status do Windows + desgaste + erros de mídia + reserva disponível. */
export function diskLevel(d: DiskHealth): HealthLevel {
  const status = (d.healthStatus ?? '').toLowerCase();
  if (status === 'unhealthy') return 'critical';
  if (ok(d.mediaErrors) && d.mediaErrors > 0) return 'critical';
  if (ok(d.availableSparePct) && d.availableSparePct < 10) return 'critical';
  if (ok(d.wearPct) && d.wearPct >= 90) return 'critical';
  if (status === 'warning') return 'warning';
  if (ok(d.wearPct) && d.wearPct >= 70) return 'warning';
  if ((ok(d.readErrors) && d.readErrors > 0) || (ok(d.writeErrors) && d.writeErrors > 0)) return 'warning';
  if (status === 'healthy') return 'good';
  // Sem status do Windows: se pelo menos um contador veio e nada acima disparou, está ok.
  if (ok(d.wearPct) || ok(d.mediaErrors)) return 'good';
  return 'neutral';
}

export const HEALTH_LABEL: Record<HealthLevel, string> = {
  good: 'Saudável',
  warning: 'Atenção',
  critical: 'Problema',
  neutral: 'Sem dados'
};

/** Desgaste: "3% usado" / "—". */
export const wear = (v: number | null | undefined): string => (ok(v) ? `${num(v, 0)}% usado` : DASH);

/** Horas ligadas: "1.234 h (51 dias)". */
export function powerOn(hours: number | null | undefined): string {
  if (!ok(hours)) return DASH;
  const h = num(hours, 0, 'h');
  if (hours < 48) return h;
  return `${h} (${num(hours / 24, 0)} dias)`;
}

/** Contador de erros: 0 = "Nenhum". */
export function errors(v: number | null | undefined): string {
  if (!ok(v)) return DASH;
  return v === 0 ? 'Nenhum' : num(v, 0);
}

/** Nível da barra de desgaste (vida usada). */
export function wearLevel(v: number | null | undefined): 'good' | 'warning' | 'critical' {
  if (!ok(v)) return 'good';
  return v >= 90 ? 'critical' : v >= 70 ? 'warning' : 'good';
}

// ---------- versões de driver ----------

/** Compara "32.0.21030.2001" com "32.0.21025.10016" numericamente parte a parte. */
export function compareVersions(a: string | null | undefined, b: string | null | undefined): number {
  const pa = (a ?? '').match(/\d+/g)?.map(Number) ?? [];
  const pb = (b ?? '').match(/\d+/g)?.map(Number) ?? [];
  const n = Math.max(pa.length, pb.length);
  for (let i = 0; i < n; i++) {
    const x = pa[i] ?? 0;
    const y = pb[i] ?? 0;
    if (x !== y) return x < y ? -1 : 1;
  }
  return 0;
}

const time = (iso: string | null | undefined): number | null => {
  if (!iso) return null;
  const t = Date.parse(iso);
  return Number.isNaN(t) ? null : t;
};

/**
 * Mais novas primeiro: pela data quando as duas têm; senão pela versão WDDM (comparável entre
 * fontes); senão pela versão do fabricante. Empate: as locais (já usadas neste PC) primeiro.
 */
export function sortGpuVersions(list: GpuDriverVersion[]): GpuDriverVersion[] {
  return [...list].sort((a, b) => {
    const ta = time(a.releaseDate);
    const tb = time(b.releaseDate);
    if (ta != null && tb != null && ta !== tb) return tb - ta;
    if (a.wddmVersion && b.wddmVersion) {
      const c = compareVersions(b.wddmVersion, a.wddmVersion);
      if (c) return c;
    }
    if (ta != null && tb == null) return -1;
    if (ta == null && tb != null) return 1;
    const c = compareVersions(b.version, a.version);
    if (c) return c;
    if (a.source !== b.source) return a.source === 'local' ? -1 : 1;
    return 0;
  });
}

/** A versão instalada é esta? Compara com a versão WDDM ou a do fabricante. */
export function isInstalled(v: GpuDriverVersion, installed: string | null | undefined): boolean {
  if (!installed) return false;
  return (v.wddmVersion != null && compareVersions(v.wddmVersion, installed) === 0 && /\d/.test(installed)) || v.version === installed;
}

/** Id da versão mais nova da lista (selo "Mais recente"). */
export function latestId(list: GpuDriverVersion[]): string | null {
  return sortGpuVersions(list)[0]?.id ?? null;
}

// ---------- outros rótulos ----------

/** Ping: ordena por latência média (sem resposta por último). */
export function sortPing(list: PingResult[]): PingResult[] {
  return [...list].sort((a, b) => (a.avgMs ?? Infinity) - (b.avgMs ?? Infinity));
}

export function pingLevel(r: PingResult): 'good' | 'warning' | 'critical' | 'neutral' {
  if (!ok(r.avgMs)) return 'critical';
  if ((ok(r.lossPct) && r.lossPct >= 5) || r.avgMs >= 120 || (ok(r.jitterMs) && r.jitterMs >= 30)) return 'critical';
  if ((ok(r.lossPct) && r.lossPct > 0) || r.avgMs >= 60 || (ok(r.jitterMs) && r.jitterMs >= 10)) return 'warning';
  return 'good';
}

export function pingMethod(m: string): string {
  const s = m.toLowerCase();
  if (s === 'icmp') return 'ICMP (ping)';
  if (s.startsWith('tcp')) return 'TCP 443';
  return m || DASH;
}

/** Ordena inicialização: ativados primeiro, depois impacto alto→baixo, depois nome. */
export function sortStartup(list: StartupItem[]): StartupItem[] {
  const rank = { alto: 0, médio: 1, baixo: 2 } as const;
  return [...list].sort((a, b) => {
    if (a.enabled !== b.enabled) return a.enabled ? -1 : 1;
    const ra = a.impact ? rank[a.impact] : 3;
    const rb = b.impact ? rank[b.impact] : 3;
    if (ra !== rb) return ra - rb;
    return a.name.localeCompare(b.name, 'pt-BR');
  });
}

const ACTION_LABEL: Record<string, string> = {
  'gpu.installVersion': 'Instalar versão do driver de vídeo',
  'gpu.ddu.run': 'Remover driver de vídeo (DDU)',
  'gamemode.apply': 'Ativar Modo Jogo',
  'gamemode.revert': 'Desativar Modo Jogo',
  'startup.setEnabled': 'Alterar programa da inicialização',
  'net.dns.set': 'Trocar DNS',
  'health.memtest.schedule': 'Agendar teste de memória',
  'system.restart': 'Reiniciar o computador',
  clear_temp_files: 'Limpar arquivos temporários',
  set_power_plan: 'Trocar plano de energia',
  run_sfc: 'Verificar arquivos do sistema (SFC)',
  run_dism_restorehealth: 'Reparar imagem do Windows (DISM)',
  run_chkdsk_scan: 'Verificar disco (CHKDSK)',
  rollback_gpu_driver: 'Voltar driver de vídeo',
  install_gpu_driver_version: 'Instalar versão do driver de vídeo',
  remove_gpu_driver_ddu: 'Remover driver de vídeo (DDU)',
  schedule_memory_test: 'Agendar teste de memória',
  schedule_chkdsk_repair: 'Agendar reparo do disco',
  disable_startup_item: 'Desativar programa da inicialização',
  reset_network_stack: 'Redefinir a rede do Windows',
  restart_computer: 'Reiniciar o computador',
  undo_action: 'Desfazer ação'
};

export function actionLabel(a: Pick<ActionRecord, 'action' | 'title'>): string {
  return a.title?.trim() || ACTION_LABEL[a.action] || a.action;
}

/** Mais recentes primeiro. */
export function sortActions(list: ActionRecord[]): ActionRecord[] {
  return [...list].sort((a, b) => Date.parse(b.time) - Date.parse(a.time));
}
