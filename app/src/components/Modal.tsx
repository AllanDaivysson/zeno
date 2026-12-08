// Modal acessível (Esc fecha quando permitido, foco preso no diálogo) e confirmação de ações que
// alteram o PC.
import { AlertTriangle, Info } from 'lucide-react';
import { useEffect, useId, useRef, useState, type ReactNode } from 'react';
import { errorMessage } from '../lib/client';
import { clamp } from '../lib/format';
import type { DriversProgress, NetProgress } from '../types';
import { Btn, ErrorBox } from './ui';

export function Modal({ title, onClose, closable = true, wide, children }: { title: ReactNode; onClose: () => void; closable?: boolean; wide?: boolean; children: ReactNode }) {
  const id = useId();
  const ref = useRef<HTMLDivElement>(null);
  const closeRef = useRef(onClose);
  closeRef.current = onClose;
  const closableRef = useRef(closable);
  closableRef.current = closable;

  useEffect(() => {
    const prev = document.activeElement as HTMLElement | null;
    const box = ref.current;
    // Foca o primeiro elemento com autoFocus ou o próprio diálogo.
    if (box && !box.contains(document.activeElement)) box.focus();
    const onKey = (e: KeyboardEvent): void => {
      if (e.key === 'Escape' && closableRef.current) {
        e.stopPropagation();
        closeRef.current();
        return;
      }
      if (e.key !== 'Tab' || !box) return;
      const items = [...box.querySelectorAll<HTMLElement>('button:not(:disabled), input:not(:disabled), textarea:not(:disabled), select:not(:disabled), a[href], [tabindex]:not([tabindex="-1"])')];
      const first = items[0];
      const last = items[items.length - 1];
      if (!first || !last) return;
      if (e.shiftKey && document.activeElement === first) {
        e.preventDefault();
        last.focus();
      } else if (!e.shiftKey && document.activeElement === last) {
        e.preventDefault();
        first.focus();
      }
    };
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('keydown', onKey);
      prev?.focus?.();
    };
  }, []);

  return (
    <div className="modal-back" role="presentation" onClick={(e) => e.target === e.currentTarget && closable && onClose()}>
      <div ref={ref} tabIndex={-1} className={`modal${wide ? ' wide' : ''}`} role="dialog" aria-modal="true" aria-labelledby={id}>
        <h2 id={id}>{title}</h2>
        {children}
      </div>
    </div>
  );
}

export interface ConfirmSpec {
  title: string;
  /** O que vai acontecer, em linguagem clara. */
  body: ReactNode;
  confirmLabel: string;
  danger?: boolean;
  /** Ação sem desfazer: mostra o aviso destacado. */
  irreversible?: string | boolean;
  /** Substitui o aviso padrão de "dá para desfazer" (null = sem aviso). */
  footnote?: ReactNode | null;
  onConfirm: () => Promise<unknown> | void;
}

/** Confirmação explícita para qualquer ação que altera o PC. */
export function ConfirmModal({ spec, onClose }: { spec: ConfirmSpec; onClose: () => void }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const run = async (): Promise<void> => {
    setBusy(true);
    setError(null);
    try {
      await spec.onConfirm();
      onClose();
    } catch (e) {
      setError(errorMessage(e));
      setBusy(false);
    }
  };
  return (
    <Modal title={spec.title} onClose={onClose} closable={!busy}>
      <div className="confirm-body">{spec.body}</div>
      {spec.irreversible ? (
        <div className="callout warn mt">
          <AlertTriangle size={16} />
          <div>{typeof spec.irreversible === 'string' ? spec.irreversible : 'Esta ação não tem desfazer.'}</div>
        </div>
      ) : spec.footnote === null ? null : (
        <div className="callout mt">
          <Info size={16} />
          <div>{spec.footnote ?? 'O estado anterior fica guardado: dá para desfazer em Ajustes → Histórico de ações.'}</div>
        </div>
      )}
      {error ? (
        <div className="mt">
          <ErrorBox message={error} />
        </div>
      ) : null}
      <div className="modal-foot">
        <Btn onClick={onClose} disabled={busy}>
          Cancelar
        </Btn>
        <Btn variant={spec.danger ? 'danger-solid' : 'primary'} onClick={() => void run()} busy={busy} autoFocus>
          {spec.confirmLabel}
        </Btn>
      </div>
    </Modal>
  );
}

/** Hook simples: `ask(spec)` abre a confirmação; renderize `dialog`. */
export function useConfirm(): { ask: (spec: ConfirmSpec) => void; dialog: ReactNode } {
  const [spec, setSpec] = useState<ConfirmSpec | null>(null);
  return { ask: setSpec, dialog: spec ? <ConfirmModal spec={spec} onClose={() => setSpec(null)} /> : null };
}

/** Barra de progresso com etapa e mensagem (drivers.progress / net.progress). */
export function ProgressBox({ progress, title, fallback = 'Preparando…' }: { progress: DriversProgress | NetProgress | null; title: string; fallback?: string }) {
  const pct = progress && Number.isFinite(progress.percent) ? clamp(progress.percent, 0, 100) : null;
  return (
    <div>
      <div className="row between">
        <b>{title}</b>
        <span className="sub">{pct != null ? `${Math.round(pct)}%` : ''}</span>
      </div>
      <div className={`progress${pct == null ? ' indeterminate' : ''}`} role="progressbar" aria-label={title} aria-valuemin={0} aria-valuemax={100} aria-valuenow={pct ?? undefined}>
        <i style={{ width: `${pct ?? 0}%` }} />
      </div>
      <div className="sub" aria-live="polite">
        {progress?.message || fallback}
      </div>
    </div>
  );
}
