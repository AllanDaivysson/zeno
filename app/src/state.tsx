// Estado global do app: conexão com o serviço, settings, streams ao vivo e navegação.
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { ServiceClient, errorMessage } from './lib/client';
import type { Host } from './lib/host';
import type { CrashEvent, DriverDevice, DriversProgress, DriverInstallResult, GameFrame, RtssStatus, SensorFrame, Settings, SvcStatus } from './types';

export type Tab = 'painel' | 'jogos' | 'crashes' | 'drivers' | 'ajustes';
export const LIVE_WINDOW = 60;

export interface Toast {
  id: number;
  text: string;
  error: boolean;
}

export interface DriversScan {
  devices: DriverDevice[];
  scannedAt: string;
  lastInstall?: DriverInstallResult[];
}

interface AppState {
  host: Host;
  client: ServiceClient;
  status: SvcStatus;
  running: boolean;
  settings: Settings | null;
  settingsError: string | null;
  reloadSettings: () => void;
  saveSettings: (patch: Partial<Settings> & { aiKey?: string }) => Promise<Settings>;
  sensors: SensorFrame[];
  latest: SensorFrame | null;
  game: GameFrame[];
  latestGame: GameFrame | null;
  /** Date.now() do último evento `game` recebido */
  lastGameAt: number;
  capturing: boolean;
  setCapturing: (v: boolean) => void;
  overlayActive: boolean;
  rtss: RtssStatus | null;
  refreshRtss: () => void;
  tab: Tab;
  setTab: (t: Tab) => void;
  /** crashes recebidos ao vivo (`crash.new`) nesta sessão */
  newCrashes: CrashEvent[];
  unseenCrashes: number;
  markCrashesSeen: () => void;
  driversScan: DriversScan | null;
  setDriversScan: (s: DriversScan | null) => void;
  /** Análise de drivers em andamento (fica no estado global para sobreviver à troca de aba). */
  driversScanning: boolean;
  driversProgress: DriversProgress | null;
  driversError: string | null;
  scanDrivers: () => Promise<DriversScan | null>;
  toasts: Toast[];
  toast: (text: string, error?: boolean) => void;
}

const Ctx = createContext<AppState | null>(null);

export function useApp(): AppState {
  const v = useContext(Ctx);
  if (!v) throw new Error('useApp fora do AppProvider');
  return v;
}

const THEME_KEY = 'zeno.theme';

/** Aplica o tema (claro/escuro/sistema) e guarda localmente para evitar flash no próximo início. */
export function applyTheme(theme: Settings['theme'] | null): void {
  const t = theme ?? (localStorage.getItem(THEME_KEY) as Settings['theme'] | null) ?? 'light';
  if (theme) localStorage.setItem(THEME_KEY, theme);
  const dark = t === 'dark' || (t === 'system' && window.matchMedia('(prefers-color-scheme: dark)').matches);
  document.documentElement.dataset.theme = dark ? 'dark' : 'light';
}

export function AppProvider({ host, client, children }: { host: Host; client: ServiceClient; children: ReactNode }) {
  const [status, setStatus] = useState<SvcStatus>(client.status);
  const [settings, setSettings] = useState<Settings | null>(null);
  const [settingsError, setSettingsError] = useState<string | null>(null);
  const [settingsNonce, setSettingsNonce] = useState(0);
  const [sensors, setSensors] = useState<SensorFrame[]>([]);
  const [game, setGame] = useState<GameFrame[]>([]);
  const [lastGameAt, setLastGameAt] = useState(0);
  const [capturing, setCapturing] = useState(false);
  const [overlayActive, setOverlayActive] = useState(false);
  const [rtss, setRtss] = useState<RtssStatus | null>(null);
  const [rtssNonce, setRtssNonce] = useState(0);
  const [tab, setTab] = useState<Tab>('painel');
  const [newCrashes, setNewCrashes] = useState<CrashEvent[]>([]);
  const [unseenCrashes, setUnseenCrashes] = useState(0);
  const [driversScan, setDriversScan] = useState<DriversScan | null>(null);
  const [driversScanning, setDriversScanning] = useState(false);
  const [driversProgress, setDriversProgress] = useState<DriversProgress | null>(null);
  const [driversError, setDriversError] = useState<string | null>(null);
  const scanningRef = useRef(false);
  const [toasts, setToasts] = useState<Toast[]>([]);
  const toastId = useRef(0);
  const running = status.state === 'running';

  const toast = useCallback((text: string, error = false) => {
    const id = ++toastId.current;
    setToasts((t) => [...t, { id, text, error }]);
    setTimeout(() => setToasts((t) => t.filter((x) => x.id !== id)), error ? 6000 : 3200);
  }, []);

  useEffect(() => client.onStatus(setStatus), [client]);

  // Ao (re)conectar, o serviço novo não está capturando nada.
  useEffect(() => {
    if (!running) {
      setCapturing(false);
      setGame([]);
    }
  }, [running]);

  useEffect(() => {
    const offSensors = client.subscribe('sensors', (f) => setSensors((prev) => [...prev.slice(-(LIVE_WINDOW - 1)), f]));
    const offGame = client.subscribe('game', (g) => {
      setCapturing(true);
      setLastGameAt(Date.now());
      setGame((prev) => {
        // Outro processo: recomeça o gráfico.
        const base = prev.length && prev[prev.length - 1]?.pid !== g.pid ? [] : prev;
        return [...base.slice(-(LIVE_WINDOW - 1)), g];
      });
    });
    const offCrash = client.subscribe('crash.new', (c) => {
      setNewCrashes((prev) => [c, ...prev.filter((x) => x.id !== c.id)]);
      setUnseenCrashes((n) => n + 1);
    });
    return () => {
      offSensors();
      offGame();
      offCrash();
    };
  }, [client]);

  // Primeira leitura imediata (sem esperar o próximo evento de 1 Hz).
  useEffect(() => {
    if (!running) return;
    let cancelled = false;
    client.request('sensors.snapshot').then(
      (f) => !cancelled && setSensors((prev) => (prev.length ? prev : [f])),
      () => undefined
    );
    return () => {
      cancelled = true;
    };
  }, [client, running]);

  // Overlay ativado pelo atalho/bandeja: o Rust já pediu games.start ao serviço.
  useEffect(() => {
    let off: (() => void) | undefined;
    let disposed = false;
    host
      .onOverlayState((active) => {
        setOverlayActive(active);
        if (active) setCapturing(true);
      })
      .then((u) => (disposed ? u() : (off = u)));
    host.overlayIsActive().then(setOverlayActive, () => undefined);
    return () => {
      disposed = true;
      off?.();
    };
  }, [host]);

  // Settings
  useEffect(() => {
    if (!running) return;
    let cancelled = false;
    client.request('settings.get').then(
      (s) => {
        if (cancelled) return;
        setSettings(s);
        setSettingsError(null);
      },
      (e: unknown) => !cancelled && setSettingsError(errorMessage(e))
    );
    return () => {
      cancelled = true;
    };
  }, [client, running, settingsNonce]);

  useEffect(() => {
    applyTheme(settings?.theme ?? null);
    if (settings?.theme !== 'system') return;
    const mq = window.matchMedia('(prefers-color-scheme: dark)');
    const fn = (): void => applyTheme('system');
    mq.addEventListener('change', fn);
    return () => mq.removeEventListener('change', fn);
  }, [settings?.theme]);

  // RTSS (para decidir entre OSD do RTSS e a janela própria do overlay)
  useEffect(() => {
    if (!running) return;
    let cancelled = false;
    const load = (): void => {
      client.request('rtss.status').then(
        (r) => !cancelled && setRtss(r),
        () => !cancelled && setRtss(null)
      );
    };
    load();
    const t = setInterval(load, 30_000);
    return () => {
      cancelled = true;
      clearInterval(t);
    };
  }, [client, running, rtssNonce]);

  // Configuração do overlay/atalho no shell Rust
  const overlaySettings = settings?.overlay;
  const rtssRunning = rtss?.running ?? false;
  useEffect(() => {
    if (!overlaySettings) return;
    host
      .overlayConfigure({ ...overlaySettings, rtssRunning })
      .catch((e: unknown) => toast(errorMessage(e), true));
  }, [host, overlaySettings, rtssRunning, toast]);

  const scanDrivers = useCallback(async (): Promise<DriversScan | null> => {
    if (scanningRef.current) return null;
    scanningRef.current = true;
    setDriversScanning(true);
    setDriversError(null);
    setDriversProgress(null);
    const off = client.subscribe('drivers.progress', setDriversProgress);
    try {
      const r = await client.request('drivers.scan');
      const scan = { devices: r.devices, scannedAt: r.scannedAt };
      setDriversScan(scan);
      return scan;
    } catch (e) {
      setDriversError(errorMessage(e));
      return null;
    } finally {
      off();
      scanningRef.current = false;
      setDriversScanning(false);
    }
  }, [client]);

  const saveSettings = useCallback(
    async (patch: Partial<Settings> & { aiKey?: string }) => {
      const s = await client.request('settings.set', patch);
      setSettings(s);
      return s;
    },
    [client]
  );

  const value = useMemo<AppState>(
    () => ({
      host,
      client,
      status,
      running,
      settings,
      settingsError,
      reloadSettings: () => setSettingsNonce((n) => n + 1),
      saveSettings,
      sensors,
      latest: sensors[sensors.length - 1] ?? null,
      game,
      latestGame: game[game.length - 1] ?? null,
      lastGameAt,
      capturing,
      setCapturing,
      overlayActive,
      rtss,
      refreshRtss: () => setRtssNonce((n) => n + 1),
      tab,
      setTab,
      newCrashes,
      unseenCrashes,
      markCrashesSeen: () => setUnseenCrashes(0),
      driversScan,
      setDriversScan,
      driversScanning,
      driversProgress,
      driversError,
      scanDrivers,
      toasts,
      toast
    }),
    [host, client, status, running, settings, settingsError, saveSettings, sensors, game, lastGameAt, capturing, overlayActive, rtss, tab, newCrashes, unseenCrashes, driversScan, driversScanning, driversProgress, driversError, scanDrivers, toasts, toast]
  );

  return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}

export interface AsyncState<T> {
  data: T | undefined;
  error: string | null;
  loading: boolean;
  /** true enquanto o serviço não está disponível */
  waiting: boolean;
  reload: () => void;
  setData: (fn: (prev: T | undefined) => T | undefined) => void;
}

/** Executa `fn` quando o serviço está rodando (e de novo após reinícios ou `reload`). */
export function useServiceData<T>(fn: (client: ServiceClient) => Promise<T>, deps: unknown[]): AsyncState<T> {
  const { client, running } = useApp();
  const [data, setData] = useState<T | undefined>(undefined);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [nonce, setNonce] = useState(0);
  const fnRef = useRef(fn);
  fnRef.current = fn;

  useEffect(() => {
    if (!running) return;
    let cancelled = false;
    setLoading(true);
    setError(null);
    fnRef.current(client).then(
      (d) => {
        if (cancelled) return;
        setData(d);
        setLoading(false);
      },
      (e: unknown) => {
        if (cancelled) return;
        setError(errorMessage(e));
        setLoading(false);
      }
    );
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [client, running, nonce, ...deps]);

  return {
    data,
    error,
    loading: loading && running,
    waiting: !running,
    reload: () => setNonce((n) => n + 1),
    setData: (f) => setData((prev) => f(prev))
  };
}
