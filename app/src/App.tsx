import { Moon, ShieldAlert, Sun } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { Badge } from './components/ui';
import { errorMessage } from './lib/client';
import { applyTheme, useApp, useLive, type Tab } from './state';
import { Crashes } from './views/Crashes';
import { Dashboard } from './views/Dashboard';
import { Drivers } from './views/Drivers';
import { Games } from './views/Games';
import { Optimize } from './views/Optimize';
import { RoutesView } from './views/Routes';
import { SettingsView } from './views/Settings';

const TABS: { id: Tab; label: string }[] = [
  { id: 'painel', label: 'Painel' },
  { id: 'jogos', label: 'Jogos' },
  { id: 'rotas', label: 'Rotas' },
  { id: 'otimizar', label: 'Otimizar' },
  { id: 'crashes', label: 'Crashes' },
  { id: 'drivers', label: 'Drivers' },
  { id: 'ajustes', label: 'Ajustes' }
];

export function ZenoLogo({ size = 24 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2.4} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M6.5 6.5h11L6.5 17.5h11" />
      <path d="M3 12h3.2l1.3-2.2 1.6 4.4 1.2-2.2H12" strokeWidth={1.7} opacity={0.75} />
    </svg>
  );
}

function ServiceBadge() {
  const { status } = useApp();
  if (status.state === 'running') return <Badge level="good">Serviço ativo</Badge>;
  if (status.state === 'failed')
    return (
      <span title={status.message ?? undefined}>
        <Badge level="critical">Serviço com falha</Badge>
      </span>
    );
  return (
    <span title={status.message ?? undefined}>
      <Badge level="warning">{status.attempt === 0 ? 'Iniciando serviço…' : 'Reiniciando serviço…'}</Badge>
    </span>
  );
}

/** Sem o monitor elevado, sensores de administrador ficam indisponíveis; a configuração pede UAC uma vez. */
function SetupBanner() {
  const { status, client, toast } = useApp();
  const [busy, setBusy] = useState(false);
  if (status.mode !== 'limited' || status.state !== 'running') return null;
  const finish = async (): Promise<void> => {
    setBusy(true);
    try {
      const r = await client.request('app.installMonitor', { confirmed: true });
      toast(r.message);
    } catch (e) {
      toast(errorMessage(e), true);
    } finally {
      setBusy(false);
    }
  };
  return (
    <div className="callout warn" role="status">
      <ShieldAlert size={18} />
      <div className="grow">
        <b>Configuração incompleta.</b> Sem o monitor do Zeno, temperaturas e alguns sensores ficam indisponíveis. Concluir
        pede a permissão de administrador uma vez; depois o monitor inicia sozinho ao entrar no Windows.
      </div>
      <button className="btn" onClick={() => void finish()} disabled={busy}>
        {busy ? 'Aguardando confirmação…' : 'Concluir configuração'}
      </button>
    </div>
  );
}

function ThemeToggle() {
  const { settings, saveSettings, toast } = useApp();
  const [dark, setDark] = useState(() => document.documentElement.dataset.theme === 'dark');
  useEffect(() => {
    const root = document.documentElement;
    const mo = new MutationObserver(() => setDark(root.dataset.theme === 'dark'));
    mo.observe(root, { attributes: true, attributeFilter: ['data-theme'] });
    return () => mo.disconnect();
  }, []);
  const toggle = (): void => {
    const next = dark ? 'light' : 'dark';
    applyTheme(next);
    if (settings) saveSettings({ theme: next }).catch((e: unknown) => toast(errorMessage(e), true));
  };
  return (
    <button className="pill icon" onClick={toggle} title="Alternar tema claro/escuro" aria-label="Alternar tema claro/escuro">
      {dark ? <Sun size={18} /> : <Moon size={18} />}
    </button>
  );
}

function Foot() {
  const { status } = useApp();
  const { latest } = useLive();
  if (status.state !== 'running') return <div className="side-foot">{status.message ?? ' '}</div>;
  return <div className="side-foot">{latest ? `Sensores ao vivo · ${new Date(latest.t).toLocaleTimeString('pt-BR')}` : 'Aguardando sensores…'}</div>;
}

export function App() {
  const { tab, setTab, unseenCrashes, fixNeedsUser, toasts, status } = useApp();

  const mainRef = useRef<HTMLElement>(null);
  useEffect(() => {
    mainRef.current?.scrollTo({ top: 0 });
  }, [tab]);

  useEffect(() => {
    document.title = status.state === 'running' ? 'Zeno' : 'Zeno — serviço indisponível';
  }, [status.state]);

  return (
    <div className="app">
      <header className="top">
        <div className="brand">
          <span className="app-icon">
            <ZenoLogo />
          </span>
          Zeno
        </div>
        <nav className="tabs" aria-label="Seções">
          {TABS.map((t) => (
            <button key={t.id} className={`nav${tab === t.id ? ' active' : ''}`} aria-current={tab === t.id ? 'page' : undefined} onClick={() => setTab(t.id)}>
              {t.label}
              {t.id === 'crashes' && fixNeedsUser ? (
                <span className="dot warn" title="A correção por IA está esperando você" role="img" aria-label="A correção por IA está esperando você" />
              ) : t.id === 'crashes' && unseenCrashes > 0 && tab !== 'crashes' ? (
                <span className="dot" title={`${unseenCrashes} novo(s)`} role="img" aria-label={`${unseenCrashes} crash(es) novo(s)`} />
              ) : null}
            </button>
          ))}
        </nav>
        <div className="top-right">
          <div className="top-actions">
            <ServiceBadge />
            <ThemeToggle />
          </div>
          <Foot />
        </div>
      </header>
      <main ref={mainRef}>
        <SetupBanner />
        {tab === 'painel' && <Dashboard />}
        {tab === 'jogos' && <Games />}
        {tab === 'rotas' && <RoutesView />}
        {tab === 'otimizar' && <Optimize />}
        {tab === 'crashes' && <Crashes />}
        {tab === 'drivers' && <Drivers />}
        {tab === 'ajustes' && <SettingsView />}
      </main>
      <div className="toast-stack" aria-live="polite">
        {toasts.map((t) => (
          <div key={t.id} className={`toast${t.error ? ' err' : ''}`}>
            {t.text}
          </div>
        ))}
      </div>
    </div>
  );
}
