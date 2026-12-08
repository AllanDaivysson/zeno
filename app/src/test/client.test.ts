import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DEFAULT_TIMEOUT_MS, ServiceClient, ServiceError } from '../lib/client';
import type { Host } from '../lib/host';
import type { OverlayConfig, SvcStatus } from '../types';

/** Host falso: guarda o que foi enviado e permite emitir mensagens/status como o Rust faria. */
function fakeHost(initial: SvcStatus = { state: 'running', attempt: 0, message: null }) {
  const sent: { id: number; method: string; params?: unknown }[] = [];
  let onMsg: ((m: unknown) => void) | null = null;
  let onStatus: ((s: SvcStatus) => void) | null = null;
  let failSend: string | null = null;
  const cfg: OverlayConfig = { hotkey: 'Shift+F10', position: 'top-left', items: [], useRtss: false, rtssRunning: false };
  const host: Host = {
    svcSend: async (json) => {
      if (failSend) throw new Error(failSend);
      sent.push(JSON.parse(json));
    },
    svcStatus: async () => initial,
    onMessage: async (cb) => {
      onMsg = cb;
      return () => (onMsg = null);
    },
    onStatus: async (cb) => {
      onStatus = cb;
      return () => (onStatus = null);
    },
    overlayConfigure: async () => undefined,
    overlayGetConfig: async () => cfg,
    overlaySetActive: async () => undefined,
    overlayIsActive: async () => false,
    onOverlayState: async () => () => undefined,
    onOverlayConfig: async () => () => undefined,
    onOverlayNotice: async () => () => undefined,
    setAutostart: async (v) => v,
    getAutostart: async () => false,
    appVersion: async () => '0.0.0',
    openUrl: async () => undefined
  };
  return {
    host,
    sent,
    emit: (m: unknown) => onMsg?.(m),
    status: (s: SvcStatus) => onStatus?.(s),
    failNextSends: (msg: string | null) => (failSend = msg)
  };
}

const flush = () => new Promise((r) => setTimeout(r, 0));

describe('ServiceClient', () => {
  let h: ReturnType<typeof fakeHost>;
  let client: ServiceClient;

  beforeEach(async () => {
    h = fakeHost();
    client = new ServiceClient(h.host);
    await client.connect();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('envia requisições com id incremental e resolve pela resposta', async () => {
    const p1 = client.request('app.ping');
    const p2 = client.request('crashes.list', { days: 30 });
    await flush();
    expect(h.sent).toEqual([
      { id: 1, method: 'app.ping' },
      { id: 2, method: 'crashes.list', params: { days: 30 } }
    ]);
    h.emit({ id: 2, result: { events: [] } });
    h.emit({ id: 1, result: { version: '1.2.3' } });
    await expect(p1).resolves.toEqual({ version: '1.2.3' });
    await expect(p2).resolves.toEqual({ events: [] });
    expect(client.pendingCount).toBe(0);
  });

  it('aceita mensagem como string JSON', async () => {
    const p = client.request('app.ping');
    await flush();
    h.emit(JSON.stringify({ id: 1, result: { version: 'x' } }));
    await expect(p).resolves.toEqual({ version: 'x' });
  });

  it('rejeita com ServiceError quando o serviço responde erro', async () => {
    const p = client.request('crashes.explainAi', { id: 'c1' });
    await flush();
    h.emit({ id: 1, error: { code: 'ai_not_configured', message: 'Configure a chave.' } });
    const err = await p.catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ServiceError);
    expect((err as ServiceError).code).toBe('ai_not_configured');
    expect((err as ServiceError).message).toBe('Configure a chave.');
  });

  it('ignora ids desconhecidos (requisições internas do shell)', async () => {
    const p = client.request('app.ping');
    await flush();
    h.emit({ id: 1_000_000_000, result: { ok: true } });
    expect(client.pendingCount).toBe(1);
    h.emit({ id: 1, result: { version: 'v' } });
    await expect(p).resolves.toEqual({ version: 'v' });
  });

  it('aplica timeout padrão', async () => {
    vi.useFakeTimers();
    const p = client.request('app.ping');
    const caught = p.catch((e: unknown) => e);
    await vi.advanceTimersByTimeAsync(DEFAULT_TIMEOUT_MS + 1);
    const err = await caught;
    expect((err as ServiceError).code).toBe('timeout');
    expect(client.pendingCount).toBe(0);
  });

  it('drivers.install não tem timeout', async () => {
    vi.useFakeTimers();
    const p = client.request('drivers.install', { updateIds: ['a'], createRestorePoint: true, confirmed: true });
    await vi.advanceTimersByTimeAsync(60 * 60 * 1000);
    expect(client.pendingCount).toBe(1);
    h.emit({ id: 1, result: { results: [] } });
    await expect(p).resolves.toEqual({ results: [] });
  });

  it('rejeita pendentes quando o serviço reinicia', async () => {
    const statuses: string[] = [];
    client.onStatus((s) => statuses.push(s.state));
    const p = client.request('drivers.scan');
    const caught = p.catch((e: unknown) => e);
    await flush();
    h.status({ state: 'restarting', attempt: 1, message: 'caiu' });
    const err = await caught;
    expect((err as ServiceError).code).toBe('service_restarted');
    expect(client.status.state).toBe('restarting');
    expect(statuses).toEqual(['restarting']);
    // Resposta atrasada do processo antigo não quebra nada.
    h.emit({ id: 1, result: { devices: [] } });
    expect(client.pendingCount).toBe(0);
  });

  it('rejeita imediatamente se o envio falhar', async () => {
    h.failNextSends('O serviço do Zeno não está em execução no momento.');
    const err = await client.request('app.ping').catch((e: unknown) => e);
    expect((err as ServiceError).code).toBe('service_unavailable');
    expect(client.pendingCount).toBe(0);
  });

  it('entrega eventos aos assinantes e permite cancelar', async () => {
    const got: number[] = [];
    const off = client.subscribe('drivers.progress', (d) => got.push(d.percent));
    h.emit({ event: 'drivers.progress', data: { stage: 's', percent: 10, message: '' } });
    h.emit({ event: 'sensors', data: {} });
    off();
    h.emit({ event: 'drivers.progress', data: { stage: 's', percent: 20, message: '' } });
    expect(got).toEqual([10]);
  });

  it('um assinante com erro não impede os demais', async () => {
    const got: string[] = [];
    const spy = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    client.subscribe('log', () => {
      throw new Error('x');
    });
    client.subscribe('log', (d) => got.push(d.message));
    h.emit({ event: 'log', data: { level: 'info', message: 'oi' } });
    expect(got).toEqual(['oi']);
    spy.mockRestore();
  });

  it('descarta estado antigo que chega depois de um mais novo', async () => {
    h.status({ state: 'restarting', attempt: 1, message: 'caiu', seq: 5 });
    h.status({ state: 'running', attempt: 1, message: null, seq: 6 });
    // ex.: resposta atrasada de svc_status
    h.status({ state: 'restarting', attempt: 1, message: 'caiu', seq: 5 });
    expect(client.status.state).toBe('running');
    const p = client.request('app.ping');
    await flush();
    h.emit({ id: 1, result: { version: 'v' } });
    await expect(p).resolves.toEqual({ version: 'v' });
  });

  it('erro com id null (parse_error) não afeta pendentes', async () => {
    const p = client.request('app.ping');
    await flush();
    h.emit({ id: null, error: { code: 'parse_error', message: 'Mensagem JSON inválida.' } });
    expect(client.pendingCount).toBe(1);
    h.emit({ id: 1, result: { version: 'v' } });
    await expect(p).resolves.toEqual({ version: 'v' });
  });

  it('lê o estado inicial do shell ao conectar', async () => {
    const h2 = fakeHost({ state: 'failed', attempt: 3, message: 'sem binário' });
    const c2 = new ServiceClient(h2.host);
    await c2.connect();
    expect(c2.status).toEqual({ state: 'failed', attempt: 3, message: 'sem binário' });
  });
});
