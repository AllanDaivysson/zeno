import { ChevronDown, ChevronRight, KeyRound, RotateCw, ShieldCheck, Sparkles } from 'lucide-react';
import { useEffect, useMemo, useRef, useState } from 'react';
import { AiFix } from '../components/FixPanel';
import { Markdown } from '../components/Markdown';
import { AsyncView, Badge, Btn, Card, ErrorBox, Loading, Pill } from '../components/ui';
import { ServiceError, errorMessage } from '../lib/client';
import * as f from '../lib/format';
import { useApp, useServiceData } from '../state';
import type { CrashEvent, CrashKind, Severity } from '../types';

const DAYS = 30;

export const KIND_LABEL: Record<CrashKind, string> = {
  bsod: 'Tela azul',
  unexpected_shutdown: 'Desligamento inesperado',
  gpu_driver_reset: 'Driver de vídeo reiniciado',
  hardware_error: 'Erro de hardware',
  app_crash: 'Aplicativo fechou',
  app_hang: 'Aplicativo travou'
};

const SEVERITY: Record<Severity, { level: 'critical' | 'warning' | 'accent'; label: string }> = {
  critical: { level: 'critical', label: 'Crítico' },
  warning: { level: 'warning', label: 'Atenção' },
  info: { level: 'accent', label: 'Informativo' }
};

// Tolerante a valores novos vindos do serviço (não derruba a tela).
const severityOf = (s: string): (typeof SEVERITY)[Severity] => SEVERITY[s as Severity] ?? SEVERITY.info;
const kindLabel = (k: string): string => KIND_LABEL[k as CrashKind] ?? 'Evento';

/** Códigos em que tentar de novo não adianta sem o usuário mudar algo. */
const AI_NO_RETRY = new Set(['ai_invalid_key', 'ai_not_configured', 'ai_refused']);

function AiExplain({ crash }: { crash: CrashEvent }) {
  const { client, settings, setTab } = useApp();
  const [state, setState] = useState<{ loading: boolean; markdown?: string; error?: string; code?: string }>({ loading: false });
  // Ao trocar de crash com uma análise em andamento, a resposta antiga não pode cair no novo.
  const currentId = useRef(crash.id);
  currentId.current = crash.id;

  useEffect(() => setState({ loading: false }), [crash.id]);

  if (!settings) return null;
  if (!settings.aiKeySet) {
    return (
      <div className="help" style={{ display: 'flex', gap: 10, alignItems: 'center', flexWrap: 'wrap' }}>
        <KeyRound size={14} /> Quer uma explicação personalizada com IA? Configure a chave da API Claude.
        <Btn small onClick={() => setTab('ajustes')}>
          Abrir Ajustes
        </Btn>
      </div>
    );
  }

  const run = async (): Promise<void> => {
    const id = crash.id;
    setState({ loading: true });
    try {
      const r = await client.request('crashes.explainAi', { id });
      if (currentId.current === id) setState({ loading: false, markdown: r.markdown });
    } catch (e) {
      if (currentId.current === id) setState({ loading: false, error: errorMessage(e), code: e instanceof ServiceError ? e.code : undefined });
    }
  };
  const noRetry = state.code != null && AI_NO_RETRY.has(state.code);

  return (
    <div className="stack" style={{ gap: 12 }}>
      {!state.markdown ? (
        <div>
          <Pill icon={<Sparkles size={16} />} onClick={run} busy={state.loading}>
            {state.loading ? 'A IA está analisando…' : 'Explicar com IA'}
          </Pill>
        </div>
      ) : null}
      {state.loading ? <Loading text="Consultando o Claude com os dados do seu PC (pode levar até um minuto)…" /> : null}
      {state.error ? (
        <ErrorBox message={state.error} onRetry={noRetry ? undefined : run} />
      ) : null}
      {state.code === 'ai_invalid_key' || state.code === 'ai_not_configured' ? (
        <div>
          <Btn small onClick={() => setTab('ajustes')}>
            Revisar a chave em Ajustes
          </Btn>
        </div>
      ) : null}
      {state.markdown ? (
        <div className="ai-box">
          <div className="row between" style={{ marginBottom: 8 }}>
            <Badge level="accent">Explicação da IA</Badge>
            <Btn small onClick={run}>
              <RotateCw size={13} /> Gerar de novo
            </Btn>
          </div>
          <Markdown source={state.markdown} />
        </div>
      ) : null}
    </div>
  );
}

function Detail({ crash }: { crash: CrashEvent }) {
  const [raw, setRaw] = useState(false);
  useEffect(() => setRaw(false), [crash.id]);
  const sev = severityOf(crash.severity);
  return (
    <Card className="detail">
      <div className="row" style={{ marginBottom: 8 }}>
        <Badge level={sev.level}>{sev.label}</Badge>
        <span className="sub">
          {kindLabel(crash.kind)} · {f.dateTime(crash.time)} ({f.timeAgo(crash.time)})
        </span>
      </div>
      <h1>{crash.title}</h1>

      <section>
        <h2>O que aconteceu</h2>
        <p>{crash.summary || '—'}</p>
      </section>

      <section>
        <h2>Causas prováveis</h2>
        {crash.causes.length ? (
          <ul>
            {crash.causes.map((c, i) => (
              <li key={i}>{c}</li>
            ))}
          </ul>
        ) : (
          <p className="sub">Nenhuma causa específica identificada.</p>
        )}
      </section>

      <section>
        <h2>Como resolver</h2>
        {crash.solutions.length ? (
          <ol className="steps">
            {crash.solutions.map((s, i) => (
              <li key={i}>
                <span>{s}</span>
              </li>
            ))}
          </ol>
        ) : (
          <p className="sub">Sem passos sugeridos para este tipo de evento.</p>
        )}
      </section>

      <section>
        <div className="kv">
          <div>
            <div className="info-label">Código</div>
            <div className="info-value">{crash.code ?? '—'}</div>
          </div>
          <div>
            <div className="info-label">Módulo</div>
            <div className="info-value" title={crash.module}>
              {crash.module ?? '—'}
            </div>
          </div>
          <div>
            <div className="info-label">Fonte</div>
            <div className="info-value" title={crash.source}>
              {crash.source}
            </div>
          </div>
        </div>
      </section>

      <section>
        <AiExplain crash={crash} />
      </section>

      <section>
        <AiFix crash={crash} />
      </section>

      <section>
        <button className="btn small" onClick={() => setRaw((r) => !r)} aria-expanded={raw}>
          {raw ? <ChevronDown size={14} /> : <ChevronRight size={14} />} Ver detalhes técnicos
        </button>
        {raw ? <pre className="raw">{crash.raw || 'Sem texto bruto.'}</pre> : null}
      </section>
    </Card>
  );
}

export function Crashes() {
  const { newCrashes, markCrashesSeen, unseenCrashes } = useApp();
  const list = useServiceData((c) => c.request('crashes.list', { days: DAYS }), []);
  const [selected, setSelected] = useState<string | null>(null);

  useEffect(() => {
    if (unseenCrashes) markCrashesSeen();
  }, [unseenCrashes, markCrashesSeen]);

  const events = useMemo(() => {
    if (!list.data) return undefined;
    const map = new Map<string, CrashEvent>();
    for (const e of [...newCrashes, ...list.data.events]) if (!map.has(e.id)) map.set(e.id, e);
    return [...map.values()].sort((a, b) => Date.parse(b.time) - Date.parse(a.time));
  }, [list.data, newCrashes]);

  const current = events?.find((e) => e.id === selected) ?? events?.[0];

  return (
    <>
      <div className="page-head">
        <div>
          <h1>Crashes</h1>
          <div className="sub">Telas azuis, desligamentos inesperados, resets do driver de vídeo e travamentos dos últimos {DAYS} dias.</div>
        </div>
        <div className="actions">
          <Pill icon={<RotateCw size={16} />} onClick={list.reload} busy={list.loading}>
            Atualizar
          </Pill>
        </div>
      </div>
      <AsyncView state={{ ...list, data: events }} loadingText="Lendo o Visualizador de Eventos e os minidumps…">
        {(evts) =>
          evts.length === 0 ? (
            <Card>
              <div className="empty">
                <span className="empty-icon good">
                  <ShieldCheck />
                </span>
                <b>Nenhum crash nos últimos {DAYS} dias</b>
                <div>O Zeno continua de olho no Visualizador de Eventos e avisa se algo acontecer.</div>
              </div>
            </Card>
          ) : (
            <div className="split">
              <div className="list" role="listbox" aria-label="Eventos">
                {evts.map((e) => (
                  <button key={e.id} className="list-item" role="option" aria-selected={current?.id === e.id} onClick={() => setSelected(e.id)}>
                    <span className="li-title">{e.title}</span>
                    <span className="li-meta">
                      <Badge level={severityOf(e.severity).level}>{kindLabel(e.kind)}</Badge>
                      <span>{f.dateTime(e.time)}</span>
                    </span>
                  </button>
                ))}
              </div>
              {current ? <Detail crash={current} /> : null}
            </div>
          )
        }
      </AsyncView>
    </>
  );
}
