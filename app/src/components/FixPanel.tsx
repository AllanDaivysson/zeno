// Crashes → "Corrigir com IA": inicia uma execução, mostra a linha do tempo, pede aprovação das
// ações arriscadas e as ações manuais, e guarda o histórico de execuções do crash.
import { Bot, Brain, CheckCircle2, ChevronDown, ChevronRight, CircleStop, Flag, History, ShieldAlert, ShieldCheck, Sparkles, ThumbsDown, ThumbsUp, Wrench } from 'lucide-react';
import { useEffect, useMemo, useState, type ReactNode } from 'react';
import { errorMessage } from '../lib/client';
import { isActive, parseManualDetail, pendingSteps, riskInfo, runsForCrash, statusLabel, statusLevel, stepStateLabel } from '../lib/fix';
import * as f from '../lib/format';
import { listOf } from '../lib/v2';
import { useApp } from '../state';
import type { CrashEvent, FixRun, FixStep, ManualResult } from '../types';
import { Markdown } from './Markdown';
import { Modal } from './Modal';
import { Badge, Btn, ErrorBox, Loading, Pill } from './ui';

function stepIcon(s: FixStep): ReactNode {
  if (s.kind === 'thought') return <Brain size={16} />;
  if (s.kind === 'manual') return <Wrench size={16} />;
  if (s.kind === 'result') return <Flag size={16} />;
  return s.risk === 'info' || s.risk === 'safe' ? <ShieldCheck size={16} /> : <ShieldAlert size={16} />;
}

function stepLevel(s: FixStep): 'good' | 'warning' | 'critical' | 'accent' | 'neutral' {
  switch (s.state) {
    case 'ok':
    case 'done':
      return 'good';
    case 'failed':
      return 'critical';
    case 'pending_approval':
    case 'waiting_user':
      return 'warning';
    case 'running':
      return 'accent';
    default:
      return 'neutral';
  }
}

function Output({ text }: { text: string }) {
  const [open, setOpen] = useState(false);
  return (
    <div>
      <button className="btn small" onClick={() => setOpen((o) => !o)} aria-expanded={open}>
        {open ? <ChevronDown size={13} /> : <ChevronRight size={13} />} Ver saída
      </button>
      {open ? <pre className="raw">{text}</pre> : null}
    </div>
  );
}

function ApprovalBox({ run, step }: { run: FixRun; step: FixStep }) {
  const { client, toast } = useApp();
  const [busy, setBusy] = useState<'yes' | 'no' | null>(null);
  const [accepted, setAccepted] = useState(false);
  const risk = riskInfo(step.risk);
  const reusedRestorePoint = !!step.reusedRestorePoint;
  const noRecovery = !!step.recoveryWarning && !reusedRestorePoint;
  const answer = async (approved: boolean): Promise<void> => {
    setBusy(approved ? 'yes' : 'no');
    try {
      // Recusar não altera nada (sem UAC); aprovar abre o auxiliar de administrador, que confirma de novo.
      if (!approved) await client.request('fix.reject', { runId: run.runId, actionId: step.actionId });
      else
        await client.request('fix.approve', {
          runId: run.runId,
          actionId: step.actionId,
          approved: true,
          ...(noRecovery ? { withoutRestorePoint: true } : {}),
          ...(reusedRestorePoint ? { acceptRecentRestorePoint: true } : {}),
        });
    } catch (e) {
      toast(errorMessage(e), true);
    } finally {
      setBusy(null);
    }
  };
  const consentId = `consent-${step.actionId}`;
  return (
    <div className={`callout ${noRecovery || reusedRestorePoint || risk.level === 'critical' ? 'danger' : 'warn'} approval`}>
      <ShieldAlert size={18} />
      <div className="grow">
        <b>{noRecovery ? 'Sem ponto de restauração: confirme se quer continuar mesmo assim.' : reusedRestorePoint ? 'Confirme o uso do ponto de restauração existente.' : risk.approval}</b>
        {noRecovery || reusedRestorePoint ? <div>{step.recoveryWarning}</div> : null}
        <div className="help">Por que a IA quer fazer isso: {step.detail || 'a IA não explicou. Na dúvida, recuse.'}</div>
        {noRecovery || reusedRestorePoint ? (
          <label className="row" htmlFor={consentId} style={{ marginTop: 8, gap: 8, alignItems: 'flex-start' }}>
            <input id={consentId} type="checkbox" checked={accepted} onChange={(e) => setAccepted(e.target.checked)} />
            <span>{noRecovery ? 'Entendo que, se algo der errado, pode não haver como voltar atrás automaticamente.' : 'Entendo que restaurar esse ponto também pode desfazer alterações feitas depois da data indicada.'}</span>
          </label>
        ) : null}
        <div className="row" style={{ marginTop: 10 }}>
          <Btn variant="primary" busy={busy === 'yes'} disabled={busy != null || ((noRecovery || reusedRestorePoint) && !accepted)} onClick={() => void answer(true)}>
            <ThumbsUp size={14} /> {noRecovery ? 'Continuar sem ponto de restauração' : reusedRestorePoint ? 'Usar este ponto de restauração' : 'Permitir'}
          </Btn>
          <Btn busy={busy === 'no'} disabled={busy != null} onClick={() => void answer(false)}>
            <ThumbsDown size={14} /> Recusar
          </Btn>
        </div>
      </div>
    </div>
  );
}

function ManualBox({ run, step }: { run: FixRun; step: FixStep }) {
  const { client, toast } = useApp();
  const [note, setNote] = useState('');
  const [busy, setBusy] = useState<ManualResult | null>(null);
  const d = useMemo(() => parseManualDetail(step.detail), [step.detail]);
  const send = async (result: ManualResult): Promise<void> => {
    setBusy(result);
    try {
      const n = note.trim();
      await client.request('fix.manualDone', { runId: run.runId, actionId: step.actionId, result, ...(n ? { note: n } : {}) });
    } catch (e) {
      toast(errorMessage(e), true);
    } finally {
      setBusy(null);
    }
  };
  const noteId = `note-${step.actionId}`;
  return (
    <div className="manual">
      <div className="manual-head">
        <span className="manual-icon">
          <Wrench size={18} />
        </span>
        <div>
          <b>Sua vez: {step.title}</b>
          {d.reason ? <div className="help">{d.reason}</div> : null}
        </div>
      </div>
      {d.safety ? (
        <div className="callout danger" style={{ marginTop: 10 }}>
          <ShieldAlert size={16} />
          <div>{d.safety}</div>
        </div>
      ) : null}
      {d.steps.length ? (
        <ol className="steps" style={{ marginTop: 12 }}>
          {d.steps.map((s, i) => (
            <li key={i}>
              <span>{s}</span>
            </li>
          ))}
        </ol>
      ) : null}
      <label className="field" htmlFor={noteId} style={{ marginTop: 12 }}>
        Observação (opcional): o que você viu ou fez
      </label>
      <textarea id={noteId} rows={2} value={note} onChange={(e) => setNote(e.target.value)} placeholder="Ex.: troquei o pente de lugar e o PC ligou normal" />
      <div className="row" style={{ marginTop: 10 }}>
        <Btn variant="primary" busy={busy === 'done'} disabled={busy != null} onClick={() => void send('done')}>
          <CheckCircle2 size={14} /> Fiz isso
        </Btn>
        <Btn busy={busy === 'cant'} disabled={busy != null} onClick={() => void send('cant')}>
          Não consigo
        </Btn>
        <Btn busy={busy === 'skipped'} disabled={busy != null} onClick={() => void send('skipped')}>
          Pular
        </Btn>
      </div>
    </div>
  );
}

function StepItem({ run, step }: { run: FixRun; step: FixStep }) {
  const waitingManual = step.kind === 'manual' && step.state === 'waiting_user';
  return (
    <li className={`tl-item kind-${step.kind}${step.risk === 'risky' || step.risk === 'moderate' || step.risk === 'critical' ? ' risky' : ''}`}>
      <span className="tl-icon" data-level={stepLevel(step)} aria-hidden="true">
        {stepIcon(step)}
      </span>
      <div className="tl-body">
        <div className="tl-top">
          <span className="tl-title">{step.title}</span>
          <span className="tl-meta">
            {step.kind === 'action' && step.risk ? <Badge level={riskInfo(step.risk).level}>{riskInfo(step.risk).label}</Badge> : null}
            {step.kind !== 'thought' ? <Badge level={stepLevel(step)}>{stepStateLabel(step.state)}</Badge> : null}
            <span className="sub">{f.hm(step.time)}</span>
          </span>
        </div>
        {step.detail && step.state !== 'pending_approval' && step.kind !== 'manual' ? <div className="tl-detail">{step.detail}</div> : null}
        {step.state === 'running' ? <Loading text={step.tool === 'run_sfc' ? 'Executando (a verificação do sistema pode levar uns 15 minutos)…' : 'Executando…'} /> : null}
        {step.state === 'pending_approval' && run.status !== 'cancelled' ? <ApprovalBox run={run} step={step} /> : null}
        {waitingManual && run.status !== 'cancelled' ? <ManualBox run={run} step={step} /> : null}
        {step.kind === 'manual' && !waitingManual && step.detail ? <div className="tl-detail">{parseManualDetail(step.detail).steps.join(' · ')}</div> : null}
        {step.output ? <Output text={step.output} /> : null}
      </div>
    </li>
  );
}

function RunView({ run }: { run: FixRun }) {
  const { client, toast } = useApp();
  const [stopping, setStopping] = useState(false);
  const active = isActive(run);
  const stop = async (): Promise<void> => {
    setStopping(true);
    try {
      await client.request('fix.cancel', { runId: run.runId });
    } catch (e) {
      toast(errorMessage(e), true);
    } finally {
      setStopping(false);
    }
  };
  const waiting = pendingSteps(run).length > 0;
  return (
    <div className="ai-box fix-run">
      <div className="row between" style={{ marginBottom: 10 }}>
        <div className="row" style={{ gap: 8 }}>
          <Badge level={statusLevel(run.status)}>{statusLabel(run.status)}</Badge>
          <span className="sub">
            Iniciada {f.dateTime(run.startedAt)}
            {run.endedAt ? ` · terminou ${f.hm(run.endedAt)}` : ''}
          </span>
        </div>
        {active ? (
          <Btn small variant="danger" busy={stopping} onClick={() => void stop()}>
            <CircleStop size={13} /> Parar
          </Btn>
        ) : null}
      </div>
      {active && !waiting ? <Loading text="A IA está trabalhando. Você pode sair desta tela; o Zeno avisa quando precisar de você." /> : null}
      {run.steps.length ? (
        <ol className="timeline" aria-label="Passos da correção">
          {run.steps.map((s) => (
            <StepItem key={s.actionId} run={run} step={s} />
          ))}
        </ol>
      ) : null}
      {run.summary ? (
        <div className="fix-summary">
          <Badge level="accent">Resumo</Badge>
          <Markdown source={run.summary} />
        </div>
      ) : null}
    </div>
  );
}

function StartModal({ autoSafe, onClose, onStart }: { autoSafe: boolean; onClose: () => void; onStart: () => Promise<void> }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  return (
    <Modal title="Corrigir este problema com IA?" onClose={onClose} closable={!busy}>
      <div className="confirm-body">
        <p>O Claude vai investigar este crash com os dados do seu PC e tentar resolver, passo a passo:</p>
        <ul>
          <li>Primeiro só lê informações (eventos do Windows, sensores, drivers, saúde do disco).</li>
          {autoSafe ? (
            <li>Ações seguras rodam sozinhas: só verificar o disco sem reparar e trocar o plano de energia (que dá para desfazer). Isso pode ser mudado em Ajustes.</li>
          ) : (
            <li>Toda ação que altera o PC vai pedir a sua aprovação antes (opção definida em Ajustes).</li>
          )}
          <li>Ações moderadas (reparar arquivos do Windows, apagar temporários, mexer na inicialização) e críticas (trocar driver, redefinir a rede, reiniciar…) sempre esperam você clicar em “Permitir”.</li>
          <li>Se a causa provável for de hardware, a IA pede que você faça algo manualmente e espera sua resposta. Ela nunca pede para você digitar comandos.</li>
          <li>Antes da primeira mudança, o Zeno cria um ponto de restauração. Se não conseguir, ações críticas só continuam com a sua confirmação explícita.</li>
        </ul>
        <div className="callout">
          <Sparkles size={16} />
          <div>Usa a sua chave da API Claude: cada execução faz várias consultas e é cobrada na sua conta da Anthropic.</div>
        </div>
      </div>
      {error ? (
        <div className="mt">
          <ErrorBox message={error} />
        </div>
      ) : null}
      <div className="modal-foot">
        <Btn onClick={onClose} disabled={busy}>
          Cancelar
        </Btn>
        <Btn
          variant="primary"
          busy={busy}
          autoFocus
          onClick={() => {
            setBusy(true);
            setError(null);
            onStart().then(onClose, (e: unknown) => {
              setError(errorMessage(e));
              setBusy(false);
            });
          }}
        >
          <Bot size={14} /> Começar
        </Btn>
      </div>
    </Modal>
  );
}

export function AiFix({ crash }: { crash: CrashEvent }) {
  const { client, settings, fixRuns, upsertFixRuns, running } = useApp();
  const [selected, setSelected] = useState<string | null>(null);
  const [asking, setAsking] = useState(false);
  const [histError, setHistError] = useState<string | null>(null);
  const [histLoading, setHistLoading] = useState(true);
  const [histNonce, setHistNonce] = useState(0);

  useEffect(() => setSelected(null), [crash.id]);

  useEffect(() => {
    if (!running || !settings?.aiKeySet) return;
    let cancelled = false;
    setHistLoading(true);
    setHistError(null);
    client.request('fix.list', { crashId: crash.id }).then(
      (r) => {
        if (cancelled) return;
        upsertFixRuns(listOf<FixRun>(r, 'runs'));
        setHistLoading(false);
      },
      (e: unknown) => {
        if (cancelled) return;
        setHistError(errorMessage(e));
        setHistLoading(false);
      }
    );
    return () => {
      cancelled = true;
    };
  }, [client, crash.id, running, settings?.aiKeySet, upsertFixRuns, histNonce]);

  const runs = useMemo(() => runsForCrash(fixRuns, crash.id), [fixRuns, crash.id]);
  const activeRun = runs.find(isActive);
  const current = runs.find((r) => r.runId === selected) ?? activeRun ?? runs[0];

  if (!settings?.aiKeySet) return null;

  const start = async (): Promise<void> => {
    const { runId } = await client.request('fix.start', { crashId: crash.id });
    setSelected(runId);
    try {
      upsertFixRuns([await client.request('fix.get', { runId })]);
    } catch {
      // o próximo `fix.update` traz o estado
    }
  };

  return (
    <div className="stack" style={{ gap: 12 }}>
      <div className="row between">
        <div>
          <h2 style={{ margin: 0 }}>Corrigir com IA</h2>
          <div className="help">O Claude diagnostica e aplica correções com a sua supervisão. Usa a sua chave da API Claude (cobrado na sua conta).</div>
        </div>
        <Pill primary icon={<Bot size={16} />} disabled={!running || !!activeRun} onClick={() => setAsking(true)} title={activeRun ? 'Já existe uma correção em andamento para este crash' : undefined}>
          Corrigir com IA
        </Pill>
      </div>
      {histError ? <ErrorBox message={`Não foi possível carregar o histórico de correções: ${histError}`} onRetry={() => setHistNonce((n) => n + 1)} /> : null}
      {current ? <RunView run={current} /> : histLoading ? <Loading text="Carregando correções anteriores…" /> : null}
      {runs.length > 1 ? (
        <div className="fix-history">
          <div className="sub row" style={{ gap: 6, marginBottom: 6 }}>
            <History size={14} /> Execuções anteriores
          </div>
          <div className="chips">
            {runs.map((r) => (
              <button key={r.runId} className="chip" aria-pressed={r.runId === current?.runId} onClick={() => setSelected(r.runId)}>
                {f.dateTime(r.startedAt)} · {statusLabel(r.status)}
              </button>
            ))}
          </div>
        </div>
      ) : null}
      {asking ? <StartModal autoSafe={settings.aiAutoSafeActions ?? false} onClose={() => setAsking(false)} onStart={start} /> : null}
    </div>
  );
}
