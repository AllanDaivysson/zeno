// Tipos do protocolo JSON Lines entre o app e o serviço `zeno-service` (espelho do SPEC.md).
// Datas em ISO-8601 UTC. Campos em camelCase.

export type ISO = string;

export interface SystemInfo {
  os: string;
  osBuild: string;
  hostname: string;
  uptimeSec: number;
  cpu: { name: string; cores: number; threads: number; baseClockMhz: number };
  gpus: {
    name: string;
    vendor: 'nvidia' | 'amd' | 'intel' | 'other';
    vramMb: number | null;
    driverVersion: string;
    driverDate: string | null;
  }[];
  ram: { totalMb: number; modules: { capacityMb: number; speedMhz: number; manufacturer: string }[] };
  motherboard: { manufacturer: string; product: string; biosVersion: string };
  disks: { model: string; sizeGb: number; type: 'SSD' | 'HDD' | 'NVMe' | 'Unknown' }[];
  powerPlan: string;
}

export interface GpuSensors {
  name: string;
  loadPct: number | null;
  tempC: number | null;
  hotspotC: number | null;
  coreClockMhz: number | null;
  memClockMhz: number | null;
  vramUsedMb: number | null;
  vramTotalMb: number | null;
  powerW: number | null;
  fanRpm: number | null;
}

export interface SensorFrame {
  t: ISO;
  cpu: { loadPct: number | null; tempC: number | null; clockMhz: number | null; powerW: number | null; perCoreLoad: number[] };
  gpu: GpuSensors | null;
  ram: { usedMb: number; totalMb: number; loadPct: number; clockMhz: number | null };
  disks: { name: string; usedPct: number | null; tempC: number | null; activityPct: number | null }[];
  net: { downKbps: number; upKbps: number };
  /** false se o driver de baixo nível (PawnIO/ring0) não estiver disponível -> temperaturas null */
  sensorsAvailable: boolean;
  /** mensagem pt-BR explicando como habilitar */
  sensorsHint?: string;
}

export interface GameFrame {
  process: string;
  pid: number;
  fps: number;
  frameTimeMs: number;
  fps1Low: number;
  fps01Low: number;
  cpuLoadPct: number | null;
  cpuTempC: number | null;
  cpuClockMhz: number | null;
  gpuLoadPct: number | null;
  gpuTempC: number | null;
  gpuCoreClockMhz: number | null;
  gpuMemClockMhz: number | null;
  vramUsedMb: number | null;
  ramUsedMb: number | null;
  ramClockMhz: number | null;
}

export interface GameSessionPoint {
  /** segundos desde o início */
  t: number;
  fps: number;
  cpuLoad: number | null;
  gpuLoad: number | null;
}

export interface GameSession {
  id: string;
  process: string;
  startedAt: ISO;
  endedAt: ISO;
  durationSec: number;
  avgFps: number;
  fps1Low: number;
  fps01Low: number;
  maxCpuTempC: number | null;
  maxGpuTempC: number | null;
  timeline: GameSessionPoint[];
}

export type CrashKind = 'bsod' | 'unexpected_shutdown' | 'gpu_driver_reset' | 'hardware_error' | 'app_crash' | 'app_hang';
export type Severity = 'critical' | 'warning' | 'info';

export interface CrashEvent {
  id: string;
  time: ISO;
  kind: CrashKind;
  title: string;
  severity: Severity;
  code?: string;
  module?: string;
  source: string;
  summary: string;
  causes: string[];
  solutions: string[];
  raw: string;
}

export type DriverCategory = 'gpu' | 'network' | 'chipset' | 'audio' | 'storage' | 'other';

export interface DriverUpdate {
  updateId: string;
  title: string;
  version: string | null;
  source: 'windows_update' | 'winget';
  sizeMb: number | null;
  recommended: boolean;
}

export interface DriverDevice {
  category: DriverCategory;
  deviceName: string;
  manufacturer: string;
  hardwareId: string;
  installedVersion: string;
  installedDate: string | null;
  status: 'up_to_date' | 'update_available' | 'unknown';
  updates: DriverUpdate[];
  notes: string;
}

export interface DriverInstallResult {
  updateId: string;
  ok: boolean;
  rebootRequired: boolean;
  message: string;
}

export type OverlayItem = 'fps' | 'frametime' | 'cpu' | 'gpu' | 'ram' | 'vram' | 'temps' | 'clocks';
export type OverlayPosition = 'top-left' | 'top-right' | 'bottom-left' | 'bottom-right';
export type Theme = 'light' | 'dark' | 'system';

export interface Settings {
  alerts: { enabled: boolean; cpuTempLimit: number; gpuTempLimit: number };
  historyEnabled: boolean;
  overlay: { hotkey: string; position: OverlayPosition; useRtss: boolean; items: OverlayItem[] };
  autostart: boolean;
  theme: Theme;
  aiKeySet: boolean;
}

export type HistoryMetric = 'cpuTemp' | 'gpuTemp' | 'cpuLoad' | 'gpuLoad' | 'ramLoad';
export type HistoryHours = 1 | 6 | 24 | 168;
export interface HistoryPoint {
  t: ISO;
  v: number;
}

export interface DriversProgress {
  stage: string;
  percent: number;
  message: string;
}

export interface AlertEvent {
  kind: 'cpuTemp' | 'gpuTemp';
  value: number;
  limit: number;
}

export interface RtssStatus {
  installed: boolean;
  running: boolean;
  path?: string;
}

/** Mapa método -> parâmetros e resultado. */
export interface Methods {
  'system.info': { params: undefined; result: SystemInfo };
  'sensors.snapshot': { params: undefined; result: SensorFrame };
  'sensors.history': { params: { metric: HistoryMetric; hours: HistoryHours }; result: { points: HistoryPoint[] } };
  'crashes.list': { params: { days: number }; result: { events: CrashEvent[] } };
  'crashes.explainAi': { params: { id: string }; result: { markdown: string } };
  'drivers.scan': { params: undefined; result: { devices: DriverDevice[]; scannedAt: ISO } };
  'drivers.install': {
    params: { updateIds: string[]; createRestorePoint: boolean };
    result: { results: DriverInstallResult[] };
  };
  'games.start': { params: undefined; result: { ok: boolean } };
  'games.stop': { params: undefined; result: { ok: boolean } };
  'games.sessions': { params: undefined; result: { sessions: GameSession[] } };
  'rtss.status': { params: undefined; result: RtssStatus };
  'rtss.setEnabled': { params: { enabled: boolean }; result: { ok: boolean } };
  'settings.get': { params: undefined; result: Settings };
  'settings.set': { params: Partial<Settings> & { aiKey?: string }; result: Settings };
  'app.ping': { params: undefined; result: { version: string } };
}
export type Method = keyof Methods;

/** Mapa evento -> dados. */
export interface Events {
  sensors: SensorFrame;
  game: GameFrame;
  alert: AlertEvent;
  'crash.new': CrashEvent;
  'drivers.progress': DriversProgress;
  log: { level: string; message: string };
}
export type EventName = keyof Events;

export interface RpcError {
  code: string;
  message: string;
}

/** Mensagens que chegam do serviço. */
export type ServiceMessage =
  | { id: number; result: unknown; error?: undefined }
  | { id: number; error: RpcError; result?: undefined }
  | { event: string; data: unknown };

/** Estado do sidecar emitido pelo shell Rust em `svc://status`. */
export interface SvcStatus {
  state: 'restarting' | 'running' | 'failed';
  attempt: number;
  message: string | null;
  /** Cresce a cada mudança de estado; estados com seq menor que o último visto são antigos. */
  seq?: number;
}

/** Configuração do overlay mantida pelo shell Rust. */
export interface OverlayConfig {
  hotkey: string;
  position: OverlayPosition;
  items: OverlayItem[];
  useRtss: boolean;
  rtssRunning: boolean;
}
