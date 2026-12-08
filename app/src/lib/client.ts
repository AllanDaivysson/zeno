// Cliente do protocolo JSON Lines: request/response com id incremental e timeout, e assinatura
// de eventos. Requisições pendentes são rejeitadas quando o serviço reinicia.
import type { EventName, Events, Method, Methods, RpcError, SvcStatus } from '../types';
import type { Host, Unlisten } from './host';

export const DEFAULT_TIMEOUT_MS = 15_000;

/** Timeouts por método (0 = sem timeout). */
export const METHOD_TIMEOUTS: Partial<Record<Method, number>> = {
  'drivers.install': 0,
  'drivers.scan': 180_000,
  'crashes.explainAi': 180_000,
  'crashes.list': 60_000,
  'sensors.history': 30_000,
  'system.info': 30_000,
  // v2: tarefas longas (download, medições, varreduras)
  'gpu.versions': 90_000,
  'gpu.installVersion': 0,
  'gpu.ddu.status': 30_000,
  'gpu.ddu.prepare': 900_000,
  // Métodos privilegiados incluem o tempo de responder ao UAC e à confirmação do Windows.
  'gpu.ddu.run': 600_000,
  'system.restart': 300_000,
  'app.installMonitor': 300_000,
  // fix.*: respostas curtas; o progresso da execução chega por `fix.update`.
  'fix.start': 30_000,
  // fix.approve executa a ação aprovada no auxiliar (ponto de restauração incluso).
  'fix.approve': 1_800_000,
  'fix.reject': 15_000,
  'fix.resume': 15_000,
  'fix.manualDone': 15_000,
  'fix.cancel': 15_000,
  'fix.get': 15_000,
  'fix.list': 30_000,
  'health.disks': 90_000,
  'health.memtest.schedule': 300_000,
  'health.memtest.results': 60_000,
  'gamemode.status': 60_000,
  'gamemode.apply': 300_000,
  'gamemode.revert': 300_000,
  'startup.list': 90_000,
  'startup.setEnabled': 300_000,
  'net.ping': 300_000,
  'net.dns.benchmark': 300_000,
  'net.dns.set': 300_000,
  'actions.list': 30_000,
  'actions.undo': 300_000
};

export class ServiceError extends Error {
  readonly code: string;
  constructor(code: string, message: string) {
    super(message);
    this.name = 'ServiceError';
    this.code = code;
  }
}

export function errorMessage(e: unknown): string {
  if (e instanceof Error) return e.message;
  if (typeof e === 'string') return e;
  return 'Erro desconhecido.';
}

interface Pending {
  method: string;
  resolve: (v: unknown) => void;
  reject: (e: Error) => void;
  timer: ReturnType<typeof setTimeout> | null;
}

type Params<M extends Method> = Methods[M]['params'];
type RequestArgs<M extends Method> = Params<M> extends undefined ? [params?: undefined, opts?: RequestOptions] : [params: Params<M>, opts?: RequestOptions];

export interface RequestOptions {
  /** ms; 0 = sem timeout. */
  timeoutMs?: number;
}

function isObject(v: unknown): v is Record<string, unknown> {
  return typeof v === 'object' && v !== null;
}

export class ServiceClient {
  private nextId = 1;
  private readonly pending = new Map<number, Pending>();
  private readonly eventHandlers = new Map<string, Set<(data: unknown) => void>>();
  private readonly statusHandlers = new Set<(s: SvcStatus) => void>();
  private unlisten: Unlisten[] = [];
  private _status: SvcStatus = { state: 'restarting', attempt: 0, message: 'Conectando ao serviço…' };

  constructor(private readonly host: Host) {}

  get status(): SvcStatus {
    return this._status;
  }

  /** Liga os listeners do host e lê o estado atual do serviço. */
  async connect(): Promise<void> {
    this.unlisten.push(await this.host.onMessage((m) => this.handleMessage(m)));
    this.unlisten.push(await this.host.onStatus((s) => this.handleStatus(s)));
    try {
      this.handleStatus(await this.host.svcStatus());
    } catch (e) {
      this.handleStatus({ state: 'failed', attempt: 0, message: errorMessage(e) });
    }
  }

  dispose(): void {
    this.unlisten.forEach((u) => u());
    this.unlisten = [];
    this.rejectAll(new ServiceError('disposed', 'Conexão encerrada.'));
  }

  request<M extends Method>(method: M, ...args: RequestArgs<M>): Promise<Methods[M]['result']> {
    const [params, opts] = args;
    const id = this.nextId++;
    const timeoutMs = opts?.timeoutMs ?? METHOD_TIMEOUTS[method] ?? DEFAULT_TIMEOUT_MS;
    return new Promise<Methods[M]['result']>((resolve, reject) => {
      const entry: Pending = {
        method,
        resolve: resolve as (v: unknown) => void,
        reject,
        timer: null
      };
      if (timeoutMs > 0) {
        entry.timer = setTimeout(() => {
          if (this.pending.delete(id)) {
            reject(new ServiceError('timeout', 'O serviço demorou demais para responder. Tente novamente.'));
          }
        }, timeoutMs);
      }
      this.pending.set(id, entry);
      const msg = params === undefined ? { id, method } : { id, method, params };
      this.host.svcSend(JSON.stringify(msg)).catch((e: unknown) => {
        if (this.settle(id)) reject(new ServiceError('service_unavailable', errorMessage(e)));
      });
    });
  }

  subscribe<E extends EventName>(event: E, cb: (data: Events[E]) => void): () => void {
    let set = this.eventHandlers.get(event);
    if (!set) {
      set = new Set();
      this.eventHandlers.set(event, set);
    }
    const handler = cb as (data: unknown) => void;
    set.add(handler);
    return () => {
      set.delete(handler);
    };
  }

  onStatus(cb: (s: SvcStatus) => void): () => void {
    this.statusHandlers.add(cb);
    return () => {
      this.statusHandlers.delete(cb);
    };
  }

  get pendingCount(): number {
    return this.pending.size;
  }

  /** Remove a pendência e limpa o timer; retorna se existia. */
  private settle(id: number): Pending | undefined {
    const p = this.pending.get(id);
    if (!p) return undefined;
    this.pending.delete(id);
    if (p.timer) clearTimeout(p.timer);
    return p;
  }

  private handleMessage(raw: unknown): void {
    let msg: unknown = raw;
    if (typeof raw === 'string') {
      try {
        msg = JSON.parse(raw);
      } catch {
        return;
      }
    }
    if (!isObject(msg)) return;
    if (typeof msg.event === 'string') {
      const set = this.eventHandlers.get(msg.event);
      if (!set) return;
      for (const h of [...set]) {
        try {
          h(msg.data);
        } catch (e) {
          console.error(`Erro no assinante de "${msg.event}"`, e);
        }
      }
      return;
    }
    if (typeof msg.id === 'number') {
      // Ids desconhecidos (ex.: requisições internas do shell Rust) são ignorados.
      const p = this.settle(msg.id);
      if (!p) return;
      if (isObject(msg.error)) {
        const err = msg.error as Partial<RpcError>;
        p.reject(new ServiceError(String(err.code ?? 'error'), String(err.message ?? 'O serviço retornou um erro.')));
      } else {
        p.resolve(msg.result);
      }
    }
  }

  private handleStatus(s: SvcStatus): void {
    const prev = this._status;
    // A resposta de `svc_status` pode chegar depois de um evento `svc://status` mais novo.
    if (s.seq != null && prev.seq != null && s.seq < prev.seq) return;
    this._status = s;
    if (s.state !== 'running' || (prev.state === 'running' && s.attempt !== prev.attempt)) {
      this.rejectAll(new ServiceError('service_restarted', 'O serviço foi reiniciado e a operação foi interrompida. Tente novamente.'));
    }
    for (const h of [...this.statusHandlers]) h(s);
  }

  private rejectAll(err: Error): void {
    const ids = [...this.pending.keys()];
    for (const id of ids) this.settle(id)?.reject(err);
  }
}
