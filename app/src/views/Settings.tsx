import { Bell, History, Info, KeyRound, Monitor, Palette, Power, Undo2, User, Bot } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { useConfirm } from '../components/Modal';
import { OverlaySettings } from '../components/OverlaySettings';
import { AsyncView, Badge, Btn, Card, Empty, ErrorBox, LOOKS, Loading, PIcon, Segmented, Switch, UHead, Waiting } from '../components/ui';
import * as f from '../lib/format';
import { actionLabel, listOf, sortActions } from '../lib/v2';
import { errorMessage } from '../lib/client';
import { useApp, useServiceData } from '../state';
import type { ActionRecord, Settings, Theme } from '../types';

const LIMIT_MIN = 50;
const LIMIT_MAX = 105;

function useSave() {
  const { saveSettings, toast } = useApp();
  const [busy, setBusy] = useState(false);
  const save = async (patch: Partial<Settings> & { aiKey?: string }, ok?: string): Promise<boolean> => {
    setBusy(true);
    try {
      await saveSettings(patch);
      if (ok) toast(ok);
      return true;
    } catch (e) {
      toast(errorMessage(e), true);
      return false;
    } finally {
      setBusy(false);
    }
  };
  return { save, busy };
}

function Appearance({ s }: { s: Settings }) {
  const { save } = useSave();
  return (
    <Card>
      <UHead icon={<PIcon icon={<Palette />} look={LOOKS.accent} />} title="Aparência" />
      <div className="setting">
        <div className="setting-text">
          <div className="setting-title">Tema</div>
          <div className="help">“Sistema” acompanha o modo claro/escuro do Windows.</div>
        </div>
        <Segmented<Theme>
          label="Tema"
          value={s.theme}
          onChange={(theme) => void save({ theme })}
          options={[
            { value: 'light', label: 'Claro' },
            { value: 'dark', label: 'Escuro' },
            { value: 'system', label: 'Sistema' }
          ]}
        />
      </div>
    </Card>
  );
}

function LimitInput({ label, value, onSave, disabled }: { label: string; value: number; onSave: (v: number) => void; disabled: boolean }) {
  const [text, setText] = useState(String(value));
  useEffect(() => setText(String(value)), [value]);
  const n = Number(text);
  const valid = text.trim() !== '' && Number.isFinite(n) && n >= LIMIT_MIN && n <= LIMIT_MAX;
  const commit = (): void => {
    if (valid && Math.round(n) !== value) onSave(Math.round(n));
    if (!valid) setText(String(value));
  };
  return (
    <label className="field">
      {label}
      <span className="row" style={{ gap: 6 }}>
        <input
          type="number"
          min={LIMIT_MIN}
          max={LIMIT_MAX}
          value={text}
          disabled={disabled}
          onChange={(e) => setText(e.target.value)}
          onBlur={commit}
          onKeyDown={(e) => e.key === 'Enter' && commit()}
          aria-invalid={!valid}
        />
        <span>°C</span>
      </span>
      {!valid ? <span className="help" style={{ color: 'var(--error-ink)' }}>Use um valor entre {LIMIT_MIN} e {LIMIT_MAX} °C.</span> : null}
    </label>
  );
}

function Alerts({ s }: { s: Settings }) {
  const { save, busy } = useSave();
  const a = s.alerts;
  return (
    <Card>
      <UHead icon={<PIcon icon={<Bell />} look={LOOKS.gpu} />} title="Alertas de temperatura" />
      <div className="setting">
        <div className="setting-text">
          <div className="setting-title">Avisar quando esquentar</div>
          <div className="help">Notificação do Windows quando CPU ou GPU passarem do limite (no máximo 1 aviso a cada 5 minutos).</div>
        </div>
        <Switch label="Alertas de temperatura" checked={a.enabled} disabled={busy} onChange={(enabled) => void save({ alerts: { ...a, enabled } })} />
      </div>
      <div className="setting" style={{ justifyContent: 'flex-start', gap: 24 }}>
        <LimitInput label="Limite da CPU" value={a.cpuTempLimit} disabled={busy || !a.enabled} onSave={(cpuTempLimit) => void save({ alerts: { ...a, cpuTempLimit } }, 'Limite da CPU salvo.')} />
        <LimitInput label="Limite da GPU" value={a.gpuTempLimit} disabled={busy || !a.enabled} onSave={(gpuTempLimit) => void save({ alerts: { ...a, gpuTempLimit } }, 'Limite da GPU salvo.')} />
      </div>
    </Card>
  );
}

function SystemCard({ s }: { s: Settings }) {
  const { save, busy } = useSave();
  const { host, toast } = useApp();
  const [autostart, setAutostart] = useState<boolean | null>(null);
  const [autoBusy, setAutoBusy] = useState(false);
  const [autoError, setAutoError] = useState<string | null>(null);

  useEffect(() => {
    host.getAutostart().then(setAutostart, (e: unknown) => setAutoError(errorMessage(e)));
  }, [host]);

  const toggleAutostart = async (enabled: boolean): Promise<void> => {
    setAutoBusy(true);
    setAutoError(null);
    try {
      const actual = await host.setAutostart(enabled);
      setAutostart(actual);
      if (actual !== s.autostart) await save({ autostart: actual });
      toast(actual ? 'O Zeno vai iniciar junto com o Windows.' : 'O Zeno não vai mais iniciar com o Windows.');
    } catch (e) {
      setAutoError(errorMessage(e));
    } finally {
      setAutoBusy(false);
    }
  };

  return (
    <Card>
      <UHead icon={<PIcon icon={<Power />} look={LOOKS.ram} />} title="Sistema" />
      <div className="setting">
        <div className="setting-text">
          <div className="setting-title">Iniciar com o Windows</div>
          <div className="help">Abre minimizado na bandeja ao entrar no Windows, sem pedir permissão de novo (tarefa agendada).</div>
        </div>
        {autostart == null && !autoError ? <Loading text="" /> : <Switch label="Iniciar com o Windows" checked={autostart ?? false} disabled={autoBusy} onChange={(v) => void toggleAutostart(v)} />}
      </div>
      {autoError ? <ErrorBox message={autoError} /> : null}
      <div className="setting">
        <div className="setting-text">
          <div className="setting-title">Guardar histórico dos sensores</div>
          <div className="help">Uma amostra a cada 10 segundos, mantida por 7 dias. Usado nos gráficos de histórico e para enriquecer a análise de crashes.</div>
        </div>
        <Switch label="Guardar histórico" checked={s.historyEnabled} disabled={busy} onChange={(historyEnabled) => void save({ historyEnabled })} />
      </div>
    </Card>
  );
}

function AiKey({ s }: { s: Settings }) {
  const { save, busy } = useSave();
  const [key, setKey] = useState('');
  const submit = async (): Promise<void> => {
    const k = key.trim();
    if (!k) return;
    if (await save({ aiKey: k }, 'Chave salva com segurança (criptografada no seu usuário do Windows).')) setKey('');
  };
  return (
    <Card>
      <UHead icon={<PIcon icon={<KeyRound />} look={LOOKS.gpu} />} title="Explicações com IA (Claude)" />
      <p className="help" style={{ marginTop: 0 }}>
        Opcional. Com uma chave da API Claude, o botão “Explicar com IA” em Crashes gera uma explicação personalizada com os dados do seu PC. A chave fica criptografada neste computador e nunca é exibida de volta.
      </p>
      <div className="row" style={{ marginBottom: 10 }}>
        {s.aiKeySet ? <Badge level="good">Chave configurada</Badge> : <Badge level="neutral">Sem chave</Badge>}
      </div>
      <form
        className="row"
        onSubmit={(e) => {
          e.preventDefault();
          void submit();
        }}
      >
        <input type="password" placeholder={s.aiKeySet ? 'Substituir chave (sk-ant-…)' : 'sk-ant-…'} value={key} onChange={(e) => setKey(e.target.value)} style={{ flex: 1, minWidth: 220 }} autoComplete="off" spellCheck={false} aria-label="Chave da API Claude" />
        <Btn variant="primary" disabled={!key.trim() || busy} busy={busy} onClick={() => void submit()}>
          Salvar
        </Btn>
        {s.aiKeySet ? (
          <Btn variant="danger" disabled={busy} onClick={() => void save({ aiKey: '' }, 'Chave removida.')}>
            Remover
          </Btn>
        ) : null}
      </form>
      {s.aiAutoSafeActionsRevokedNotice ? (
        <div className="callout warn mt" role="status">
          <Info size={18} />
          <div className="grow">
            <b>A execução automática da IA foi desligada nesta atualização.</b>
            <div>
              Uma versão anterior do Zeno deixava a IA executar algumas ações sem perguntar. Por segurança, essa permissão não foi mantida. Se quiser, ligue de novo abaixo; agora ela só vale para verificar o disco (sem reparar) e trocar o plano de energia.
            </div>
            <div className="row" style={{ marginTop: 8 }}>
              <Btn disabled={busy} onClick={() => void save({ aiAutoSafeActionsRevokedNotice: false }, 'Aviso dispensado. A IA vai pedir aprovação para toda ação.')}>
                Manter desligada
              </Btn>
            </div>
          </div>
        </div>
      ) : null}
      <div className="setting mt" style={{ borderTop: '1px dashed var(--divider)', paddingTop: 12 }}>
        <div className="setting-text">
          <div className="setting-title">Permitir que a IA execute ações seguras sozinha</div>
          <div className="help">
            Vale para “Corrigir com IA” em Crashes: só verificar o disco (sem reparar) e trocar o plano de energia, que dá para desfazer, rodam sem perguntar. Vem desligado. Configurações antigas não concedem essa permissão automaticamente. Ações moderadas e críticas sempre pedem a sua aprovação.
          </div>
        </div>
        <Switch label="Permitir que a IA execute ações seguras sozinha" checked={s.aiAutoSafeActions ?? false} disabled={busy} onChange={(aiAutoSafeActions) => void save({ aiAutoSafeActions }, aiAutoSafeActions ? 'A IA pode executar ações seguras sozinha.' : 'A IA vai pedir aprovação para toda ação.')} />
      </div>
    </Card>
  );
}

function ActionsHistory() {
  const { client, toast } = useApp();
  const list = useServiceData((c) => c.request('actions.list').then((r) => listOf<ActionRecord>(r, 'actions')), []);
  const rows = useMemo(() => (list.data ? sortActions(list.data).slice(0, 50) : undefined), [list.data]);
  const { ask, dialog } = useConfirm();
  const undo = (a: ActionRecord): void =>
    ask({
      title: `Desfazer “${actionLabel(a)}”?`,
      confirmLabel: 'Desfazer',
      body: (
        <>
          <p>O Zeno restaura o estado que foi guardado antes desta ação ({f.dateTime(a.time)}).</p>
          <p className="help">Se algo foi mudado depois por outro programa, o valor guardado substitui o atual. Algumas ações só terminam de voltar depois de reiniciar.</p>
        </>
      ),
      footnote: null,
      onConfirm: async () => {
        const r = await client.request('actions.undo', { id: a.id, confirmed: true });
        if (!r.ok) throw new Error(r.message || 'Não foi possível desfazer.');
        toast(r.message || 'Ação desfeita.');
        list.reload();
      }
    });
  return (
    <Card>
      <div className="card-head">
        <UHead icon={<PIcon icon={<History />} look={LOOKS.disk} />} title="Histórico de ações" sub="Tudo o que o Zeno mudou no PC, por você ou pela IA" />
        <Btn small onClick={list.reload} busy={list.loading}>
          Atualizar
        </Btn>
      </div>
      <AsyncView state={{ ...list, data: rows }} loadingText="Carregando o histórico…">
        {(items) =>
          items.length === 0 ? (
            <Empty icon={<History />} title="Nenhuma ação registrada">
              Quando o Zeno mudar algo no PC (Modo Jogo, DNS, drivers, correções da IA), aparece aqui com a opção de desfazer.
            </Empty>
          ) : (
            <div className="action-list">
              {items.map((a) => (
                <div className="action-row" key={a.id}>
                  <span className="action-origin" title={a.origin === 'ai' ? 'Feito pela IA' : 'Feito por você'} aria-label={a.origin === 'ai' ? 'Feito pela IA' : 'Feito por você'} role="img">
                    {a.origin === 'ai' ? <Bot size={15} /> : <User size={15} />}
                  </span>
                  <div className="grow">
                    <div className="cell-title">{actionLabel(a)}</div>
                    <div className="cell-sub">
                      {f.dateTime(a.time)} · {a.origin === 'ai' ? 'IA' : 'Você'}
                      {a.result ? ` · ${a.result}` : ''}
                    </div>
                  </div>
                  {a.undone ? (
                    <Badge level="neutral">Desfeita</Badge>
                  ) : a.undoable ? (
                    <Btn small onClick={() => undo(a)}>
                      <Undo2 size={13} /> Desfazer
                    </Btn>
                  ) : (
                    <span className="sub" title="Esta ação não guarda um estado anterior (ex.: apps fechados, cache limpo)">
                      Sem desfazer
                    </span>
                  )}
                </div>
              ))}
            </div>
          )
        }
      </AsyncView>
      {dialog}
    </Card>
  );
}

function About() {
  const { host, status } = useApp();
  const ping = useServiceData((c) => c.request('app.ping'), []);
  const [appVersion, setAppVersion] = useState<string | null>(null);
  useEffect(() => {
    host.appVersion().then(setAppVersion, () => setAppVersion(null));
  }, [host]);
  return (
    <Card>
      <UHead icon={<PIcon icon={<Info />} look={LOOKS.accent} />} title="Sobre o Zeno" />
      <div className="kv" style={{ gridTemplateColumns: 'repeat(3, minmax(0,1fr))' }}>
        <div>
          <div className="info-label">App</div>
          <div className="info-value">{appVersion ?? '—'}</div>
        </div>
        <div>
          <div className="info-label">Serviço</div>
          <div className="info-value">{ping.data?.version ?? (ping.error ? 'sem resposta' : '—')}</div>
        </div>
        <div>
          <div className="info-label">Estado</div>
          <div className="info-value">{status.state === 'running' ? 'Em execução' : status.state === 'failed' ? 'Com falha' : 'Reiniciando'}</div>
        </div>
      </div>
      {status.message && status.state !== 'running' ? <p className="note">{status.message}</p> : null}
      <p className="note">
        Monitor e otimizador de PC para Windows. Sensores via LibreHardwareMonitor, FPS via PresentMon (Intel), atualizações via Windows Update e winget. Logs em <code>%LOCALAPPDATA%\Zeno\logs</code>.
      </p>
    </Card>
  );
}

export function SettingsView() {
  const { settings, settingsError, reloadSettings, running } = useApp();
  return (
    <>
      <div className="page-head">
        <div>
          <h1>Ajustes</h1>
          <div className="sub">As preferências ficam salvas neste PC.</div>
        </div>
      </div>
      {!settings ? (
        <Card>{settingsError ? <ErrorBox message={settingsError} onRetry={reloadSettings} /> : running ? <Loading text="Carregando ajustes…" /> : <Waiting />}</Card>
      ) : (
        <div className="grid two" style={{ alignItems: 'start' }}>
          <div className="stack">
            <Appearance s={settings} />
            <Alerts s={settings} />
            <SystemCard s={settings} />
            <ActionsHistory />
          </div>
          <div className="stack">
            <AiKey s={settings} />
            <OverlaySettings compact />
            <About />
          </div>
        </div>
      )}
      <p className="note">
        <Monitor size={12} style={{ verticalAlign: -1 }} /> Fechar a janela mantém o Zeno na bandeja, monitorando crashes e temperaturas. Para sair, use o menu do ícone na bandeja.
      </p>
    </>
  );
}
