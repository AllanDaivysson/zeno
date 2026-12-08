// Ponte com o shell Rust (comandos e eventos Tauri). Em dev com VITE_MOCK=1 é trocada por um
// mock; o ramo do mock é eliminado do build de produção (import.meta.env.DEV é `false` lá).
import { invoke } from '@tauri-apps/api/core';
import { listen } from '@tauri-apps/api/event';
import type { OverlayConfig, SvcStatus } from '../types';

export type Unlisten = () => void;

export interface Host {
  /** Escreve uma linha JSON no stdin do serviço. */
  svcSend(json: string): Promise<void>;
  svcStatus(): Promise<SvcStatus>;
  onMessage(cb: (msg: unknown) => void): Promise<Unlisten>;
  onStatus(cb: (status: SvcStatus) => void): Promise<Unlisten>;
  overlayConfigure(config: OverlayConfig): Promise<void>;
  overlayGetConfig(): Promise<OverlayConfig>;
  overlaySetActive(active: boolean): Promise<void>;
  overlayIsActive(): Promise<boolean>;
  onOverlayState(cb: (active: boolean) => void): Promise<Unlisten>;
  onOverlayConfig(cb: (config: OverlayConfig) => void): Promise<Unlisten>;
  /** Avisos do shell sobre o overlay (ex.: RTSS falhou e voltou para a janela própria). */
  onOverlayNotice(cb: (message: string) => void): Promise<Unlisten>;
  setAutostart(enabled: boolean): Promise<boolean>;
  getAutostart(): Promise<boolean>;
  appVersion(): Promise<string>;
  /** Abre um link https no navegador padrão (fora do processo elevado). */
  openUrl(url: string): Promise<void>;
}

function errorText(e: unknown): string {
  if (typeof e === 'string') return e;
  if (e instanceof Error) return e.message;
  return 'Erro desconhecido';
}

/** Comandos Rust devolvem erros como string; normaliza para Error. */
async function call<T>(cmd: string, args?: Record<string, unknown>): Promise<T> {
  try {
    return await invoke<T>(cmd, args);
  } catch (e) {
    throw new Error(errorText(e));
  }
}

export const tauriHost: Host = {
  svcSend: (json) => call('svc_send', { json }),
  svcStatus: () => call('svc_status'),
  onMessage: (cb) => listen<unknown>('svc://message', (e) => cb(e.payload)),
  onStatus: (cb) => listen<SvcStatus>('svc://status', (e) => cb(e.payload)),
  overlayConfigure: (config) => call('overlay_configure', { config }),
  overlayGetConfig: () => call('overlay_get_config'),
  overlaySetActive: (active) => call('overlay_set_active', { active }),
  overlayIsActive: () => call('overlay_is_active'),
  onOverlayState: (cb) => listen<{ active: boolean }>('overlay://state', (e) => cb(e.payload.active)),
  onOverlayConfig: (cb) => listen<OverlayConfig>('overlay://config', (e) => cb(e.payload)),
  onOverlayNotice: (cb) => listen<{ message: string }>('overlay://notice', (e) => cb(e.payload.message)),
  setAutostart: (enabled) => call('set_autostart', { enabled }),
  getAutostart: () => call('get_autostart'),
  openUrl: (url) => call('open_url', { url }),
  appVersion: async () => {
    const { getVersion } = await import('@tauri-apps/api/app');
    return getVersion();
  }
};

let hostPromise: Promise<Host> | null = null;

/** Host atual: Tauri em produção; mock apenas em `vite` dev com VITE_MOCK=1. */
export function getHost(): Promise<Host> {
  if (!hostPromise) {
    if (import.meta.env.DEV && import.meta.env.VITE_MOCK === '1') {
      hostPromise = import('./mock').then((m) => m.createMockHost());
    } else {
      hostPromise = Promise.resolve(tauriHost);
    }
  }
  return hostPromise;
}
