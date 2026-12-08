// Estado das execuções de "Corrigir com IA" (fix.*). O serviço manda o FixRun completo em cada
// `fix.update`; aqui só decidimos qual cópia é a mais nova e derivamos o que a UI precisa.
import type { FixRisk, FixRun, FixStatus, FixStep } from '../types';

export interface RiskInfo {
  label: string;
  level: 'good' | 'warning' | 'critical' | 'neutral';
  /** texto da caixa de aprovação */
  approval: string;
}

/**
 * Rótulo, cor e texto de aprovação por nível de risco. O nível vem SEMPRE do serviço (catálogo das
 * ferramentas); sem nível conhecido, a UI trata como crítico.
 */
export function riskInfo(risk: FixRisk | undefined): RiskInfo {
  switch (risk) {
    case 'info':
      return { label: 'Leitura', level: 'neutral', approval: 'Esta ação só lê informações do seu PC.' };
    case 'safe':
      return { label: 'Segura', level: 'good', approval: 'Esta ação só verifica ou pode ser desfeita depois pelo histórico de ações.' };
    case 'moderate':
      return { label: 'Moderada', level: 'warning', approval: 'Esta ação altera o seu PC e pode não ter como desfazer.' };
    case 'risky':
      return { label: 'Arriscada', level: 'warning', approval: 'Esta ação altera o seu PC e precisa da sua permissão.' };
    default:
      return {
        label: 'Crítica',
        level: 'critical',
        approval: 'Ação crítica: pode trocar drivers, deixar o PC sem rede ou reiniciar. Salve o que estiver aberto antes de permitir.',
      };
  }
}

export const TERMINAL: ReadonlySet<FixStatus> = new Set(['done', 'failed', 'cancelled']);

export const isTerminal = (r: Pick<FixRun, 'status'>): boolean => TERMINAL.has(r.status);
export const isActive = (r: Pick<FixRun, 'status'>): boolean => !TERMINAL.has(r.status);
export const needsUser = (r: Pick<FixRun, 'status'>): boolean => r.status === 'waiting_approval' || r.status === 'waiting_manual';

/** Ordem de "progresso" para comparar duas cópias da mesma execução. */
function weight(r: FixRun): number {
  return (TERMINAL.has(r.status) ? 1_000_000 : 0) + r.steps.length * 10 + r.steps.filter((s) => !OPEN_STATES.has(s.state)).length;
}

const OPEN_STATES: ReadonlySet<FixStep['state']> = new Set(['pending_approval', 'running', 'waiting_user']);

/**
 * Junta uma cópia nova com a anterior. Eventos chegam em ordem, mas a resposta de `fix.get`/
 * `fix.list` pode chegar depois de um `fix.update` mais novo: nunca voltar de um estado final para
 * um ativo, nem perder passos.
 */
export function mergeRun(prev: FixRun | undefined, next: FixRun): FixRun {
  if (!prev) return next;
  if (isTerminal(prev) && !isTerminal(next)) return prev;
  if (weight(next) < weight(prev)) return prev;
  return next;
}

export type FixRunsState = Record<string, FixRun>;

export type FixAction = { type: 'upsert'; run: FixRun } | { type: 'many'; runs: FixRun[] };

export function fixRunsReducer(state: FixRunsState, action: FixAction): FixRunsState {
  const runs = action.type === 'upsert' ? [action.run] : action.runs;
  let changed = false;
  const next: FixRunsState = { ...state };
  for (const r of runs) {
    if (!r || typeof r.runId !== 'string' || !Array.isArray(r.steps)) continue;
    const merged = mergeRun(state[r.runId], r);
    if (merged !== state[r.runId]) {
      next[r.runId] = merged;
      changed = true;
    }
  }
  return changed ? next : state;
}

/** Execuções de um crash, mais recentes primeiro. */
export function runsForCrash(state: FixRunsState, crashId: string): FixRun[] {
  return Object.values(state)
    .filter((r) => r.crashId === crashId)
    .sort((a, b) => Date.parse(b.startedAt) - Date.parse(a.startedAt));
}

/** Passos que esperam o usuário agora (aprovação de ação arriscada ou ação manual). */
export function pendingSteps(run: FixRun): FixStep[] {
  return run.steps.filter((s) => s.state === 'pending_approval' || (s.kind === 'manual' && s.state === 'waiting_user'));
}

export const STATUS_LABEL: Record<FixStatus, string> = {
  running: 'Em andamento',
  waiting_approval: 'Aguardando sua aprovação',
  waiting_manual: 'Aguardando você',
  done: 'Concluída',
  failed: 'Falhou',
  cancelled: 'Parada'
};

export const STATUS_LEVEL: Record<FixStatus, 'accent' | 'warning' | 'good' | 'critical' | 'neutral'> = {
  running: 'accent',
  waiting_approval: 'warning',
  waiting_manual: 'warning',
  done: 'good',
  failed: 'critical',
  cancelled: 'neutral'
};

export const statusLabel = (s: string): string => STATUS_LABEL[s as FixStatus] ?? s;
export const statusLevel = (s: string): (typeof STATUS_LEVEL)[FixStatus] => STATUS_LEVEL[s as FixStatus] ?? 'neutral';

export const STEP_STATE_LABEL: Record<FixStep['state'], string> = {
  pending_approval: 'Aguardando aprovação',
  running: 'Executando',
  ok: 'Concluído',
  failed: 'Falhou',
  rejected: 'Recusado',
  waiting_user: 'Aguardando você',
  done: 'Feito',
  cant: 'Não foi possível',
  skipped: 'Pulado'
};

export const stepStateLabel = (s: string): string => STEP_STATE_LABEL[s as FixStep['state']] ?? s;

/**
 * Ação manual: o serviço manda `detail` com os passos e o aviso de segurança. Aceita JSON
 * (`{steps, reason, safety}`) ou texto com uma linha por passo (linhas "Segurança:"/"Motivo:"
 * viram os campos correspondentes).
 */
export interface ManualDetail {
  steps: string[];
  reason: string | null;
  safety: string | null;
}

export function parseManualDetail(detail: string | undefined): ManualDetail {
  const out: ManualDetail = { steps: [], reason: null, safety: null };
  if (!detail) return out;
  const text = detail.trim();
  if (text.startsWith('{')) {
    try {
      const j = JSON.parse(text) as { steps?: unknown; reason?: unknown; safety?: unknown };
      if (Array.isArray(j.steps)) out.steps = j.steps.filter((s): s is string => typeof s === 'string' && s.trim() !== '');
      if (typeof j.reason === 'string' && j.reason.trim()) out.reason = j.reason.trim();
      if (typeof j.safety === 'string' && j.safety.trim()) out.safety = j.safety.trim();
      return out;
    } catch {
      // segue como texto
    }
  }
  for (const raw of text.split(/\r?\n/)) {
    const line = raw.trim();
    if (!line) continue;
    const safety = /^(seguran[çc]a|aten[çc][ãa]o|cuidado)\s*:\s*(.+)$/i.exec(line);
    if (safety?.[2]) {
      out.safety = safety[2].trim();
      continue;
    }
    const reason = /^(motivo|por qu[eê])\s*:\s*(.+)$/i.exec(line);
    if (reason?.[2]) {
      out.reason = reason[2].trim();
      continue;
    }
    out.steps.push(line.replace(/^(\d+[.)]|[-*•])\s*/, ''));
  }
  return out;
}
