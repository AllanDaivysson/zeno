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

/** Nome, ícone e arte de um jogo, achados pelo nome do processo. */
export interface GameArtInfo {
  process: string;
  name: string | null;
  exePath: string | null;
  /** ícone do executável (data URL PNG) */
  icon: string | null;
  /** banner horizontal da Steam (data URL JPEG) */
  banner: string | null;
  store: string | null;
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
  overlay: { hotkey: string; position: OverlayPosition; useRtss: boolean; items: OverlayItem[]; style: OverlayStyle };
  autostart: boolean;
  theme: Theme;
  aiKeySet: boolean;
  /** a IA pode executar ações "seguras" sem pedir aprovação (padrão false). */
  aiAutoSafeActions: boolean;
  /** a atualização desligou uma permissão concedida por versão anterior: mostrar aviso até a pessoa decidir */
  aiAutoSafeActionsRevokedNotice?: boolean;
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

// ---------------------------------------------------------------------------------------------
// v2 (SPEC-v2.md)
// ---------------------------------------------------------------------------------------------

export type GpuVendor = 'nvidia' | 'amd' | 'intel' | 'other';

export interface GpuDriverVersion {
  id: string;
  /** versão "do fabricante" quando possível (ex. Adrenalin 25.11.1 / NVIDIA 581.57) */
  version: string;
  wddmVersion: string | null;
  releaseDate: string | null;
  source: 'local' | 'vendor';
  /** true = o Zeno instala sozinho; false = abre a página oficial */
  installable: boolean;
  url: string | null;
  notes: string;
}

export interface GpuVersions {
  gpu: { name: string; vendor: GpuVendor; installedVersion: string };
  versions: GpuDriverVersion[];
  /** pt-BR: a fonte online falhou (só as versões locais foram listadas) */
  vendorError?: string | null;
}

export interface GpuInstallResult {
  ok: boolean;
  rebootRequired: boolean;
  message: string;
}

export interface DduStatus {
  downloaded: boolean;
  version: string | null;
  path: string | null;
  /** há uma limpeza agendada que ainda não rodou (pode ser cancelada) */
  pending?: boolean;
}

export type DduAfterwards = 'none' | 'installLatest' | 'installVersion';

/** Consentimento explícito exigido pelo serviço (Protocol/Consent.cs) para operações que alteram o sistema. */
export interface Consent {
  confirmed: true;
}
/** Sem ponto de restauração só com opt-out explícito. */
export interface RecoveryOptOut {
  withoutRestorePoint?: true;
}

export interface DduRunParams {
  vendor: 'amd' | 'nvidia' | 'intel';
  afterwards: DduAfterwards;
  versionId?: string;
  createRestorePoint: boolean;
  restartNow?: boolean;
  confirmed: true;
  withoutRestorePoint?: true;
}

export type FixRisk = 'info' | 'safe' | 'moderate' | 'critical' | 'risky';

export type FixStatus = 'running' | 'waiting_approval' | 'waiting_manual' | 'done' | 'failed' | 'cancelled';
export type FixStepState = 'pending_approval' | 'running' | 'ok' | 'failed' | 'rejected' | 'waiting_user' | 'done' | 'cant' | 'skipped';

export interface FixStep {
  actionId: string;
  time: ISO;
  kind: 'thought' | 'action' | 'manual' | 'result';
  tool?: string;
  title: string;
  detail?: string;
  /** definido pelo serviço; 'risky' só em execuções antigas */
  risk?: FixRisk;
  /** ação crítica parada por falta de ponto de restauração: pedir consentimento explícito */
  recoveryWarning?: string;
  reusedRestorePoint?: boolean;
  state: FixStepState;
  output?: string;
}

export interface FixRun {
  runId: string;
  crashId: string;
  status: FixStatus;
  startedAt: ISO;
  endedAt: ISO | null;
  /** markdown final pt-BR */
  summary: string | null;
  steps: FixStep[];
}

export type ManualResult = 'done' | 'cant' | 'skipped';

export interface DiskHealth {
  model: string;
  type: string;
  healthStatus: 'Healthy' | 'Warning' | 'Unhealthy' | string | null;
  tempC: number | null;
  wearPct: number | null;
  powerOnHours: number | null;
  readErrors: number | null;
  writeErrors: number | null;
  mediaErrors: number | null;
  unsafeShutdowns: number | null;
  availableSparePct: number | null;
  source: string | null;
  assessment: string;
  sizeGb?: number | null;
}

export interface MemtestResults {
  lastRun: ISO | null;
  passed: boolean | null;
  message: string;
}

export type GameModeItemId = 'ultimatePowerPlan' | 'windowsGameMode' | 'hags' | 'closeBackgroundApps' | 'clearShaderCache' | 'disableXboxGameBarCapture';

export interface BackgroundApp {
  /** nome do processo, ex. "chrome.exe" (usado em `closeApps`) */
  process: string;
  name: string;
  memoryMb: number | null;
  count?: number | null;
}

export interface GameModeItem {
  id: GameModeItemId | string;
  title?: string;
  description?: string;
  /** já aplicado/ligado no momento */
  active: boolean;
  supported: boolean;
  unsupportedReason?: string | null;
  requiresRestart: boolean;
  /** false para itens sem desfazer (apps fechados, cache limpo) */
  undoable?: boolean;
  /** texto pt-BR do estado atual, ex. "Plano atual: Equilibrado" */
  state?: string | null;
  /** só em closeBackgroundApps */
  apps?: BackgroundApp[];
}

export interface GameModeStatus {
  active: boolean;
  items: GameModeItem[];
}

export interface GameModeResult {
  results?: { id: string; ok: boolean; message: string }[];
  rebootRequired?: boolean;
}

export type StartupLocation = 'HKCU Run' | 'HKLM Run' | 'HKLM Run (32-bit)' | 'Pasta Inicializar' | 'Pasta Inicializar (todos)' | 'Tarefa agendada';

export interface StartupItem {
  id: string;
  name: string;
  publisher: string | null;
  command: string;
  location: StartupLocation | string;
  enabled: boolean;
  impact: 'alto' | 'médio' | 'baixo' | null;
  impactSource: string | null;
  signed: boolean | null;
  /** ícone do programa (data URL PNG) */
  icon?: string | null;
}

export interface PingResult {
  target: string;
  name: string;
  method: 'icmp' | 'tcp' | string;
  avgMs: number | null;
  minMs?: number | null;
  maxMs?: number | null;
  jitterMs: number | null;
  lossPct: number | null;
  samples?: number | null;
  error?: string | null;
}

export type DnsProvider = 'cloudflare' | 'google' | 'quad9';

export interface DnsBenchmarkEntry {
  provider: 'current' | DnsProvider;
  name: string;
  servers: string[];
  avgMs: number | null;
  failures?: number | null;
}

export interface DnsCurrent {
  adapter: string | null;
  servers: string[];
  /** provedor reconhecido, "dhcp" (automático) ou "custom" */
  provider: DnsProvider | 'dhcp' | 'custom' | null;
}

export interface DnsBenchmark {
  current: DnsCurrent | null;
  results: DnsBenchmarkEntry[];
}

export interface GameServer {
  ip: string;
  port: number;
  packets: number;
  bytes: number;
  lastSeen: ISO;
  /** trocou pacotes nos últimos 5 s */
  active: boolean;
}

export interface LearnedServer {
  ip: string;
  port: number;
  lastSeen: ISO;
  lastPingMs: number | null;
}

export interface GameServers {
  process: string | null;
  pid: number | null;
  watching: boolean;
  watchError: string | null;
  live: GameServer[];
  learned: LearnedServer[];
}

export type RouteZone = 'casa' | 'provedor' | 'internet';

export interface RouteHop {
  ttl: number;
  ip: string | null;
  rttMs: number | null;
  lossPct: number | null;
  host: string | null;
  zone: RouteZone | null;
}

export interface RouteTrace {
  target: string;
  reached: boolean;
  hops: RouteHop[];
  analysis: string;
  worstHop: number | null;
}

export interface RoutePing {
  ip: string;
  avgMs: number | null;
  minMs: number | null;
  maxMs: number | null;
  jitterMs: number | null;
  lossPct: number | null;
  samples: number;
}

export interface SpeedTestResult {
  time: ISO;
  downloadMbps: number | null;
  uploadMbps: number | null;
  latencyMs: number | null;
  jitterMs: number | null;
  server: string;
  downloadedMb: number;
  uploadedMb: number;
  error: string | null;
}

export interface SpeedProgress {
  phase: 'latency' | 'download' | 'upload' | 'done';
  percent: number;
  /** velocidade no último quarto de segundo */
  mbps: number | null;
  message: string;
}

export interface NetProgress {
  percent: number;
  message: string;
}

export interface ActionRecord {
  id: string;
  time: ISO;
  origin: 'user' | 'ai';
  action: string;
  /** pt-BR, quando o serviço manda um título legível */
  title?: string | null;
  params?: unknown;
  result?: string | null;
  undoable: boolean;
  undone?: boolean;
}

export interface OkMessage {
  ok: boolean;
  message?: string | null;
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
    params: { updateIds: string[]; createRestorePoint: boolean } & Consent & RecoveryOptOut;
    result: { results: DriverInstallResult[] };
  };
  'games.start': { params: undefined; result: { ok: boolean } };
  'games.stop': { params: undefined; result: { ok: boolean } };
  'games.sessions': { params: undefined; result: { sessions: GameSession[] } };
  'games.art': { params: { processes: string[] }; result: { items: GameArtInfo[] } };
  'rtss.status': { params: undefined; result: RtssStatus };
  'rtss.setEnabled': { params: { enabled: boolean }; result: { ok: boolean } };
  'settings.get': { params: undefined; result: Settings };
  'settings.set': { params: Partial<Settings> & { aiKey?: string }; result: Settings };
  'app.ping': { params: undefined; result: { version: string } };
  'app.installMonitor': { params: Consent; result: { ok: boolean; message: string } };
  // v2
  'gpu.versions': { params: undefined; result: GpuVersions };
  'gpu.installVersion': { params: { id: string; createRestorePoint: boolean } & Consent & RecoveryOptOut; result: GpuInstallResult };
  'gpu.ddu.status': { params: undefined; result: DduStatus };
  'gpu.ddu.prepare': { params: undefined; result: DduStatus };
  'gpu.ddu.run': { params: DduRunParams; result: OkMessage };
  'gpu.ddu.cancel': { params: undefined; result: OkMessage };
  'system.restart': { params: { delaySec: number } & Consent; result: OkMessage };
  'fix.start': { params: { crashId: string }; result: { runId: string } };
  'fix.approve': { params: { runId: string; actionId: string; approved: boolean; withoutRestorePoint?: boolean }; result: unknown };
  'fix.manualDone': { params: { runId: string; actionId: string; result: ManualResult; note?: string }; result: unknown };
  'fix.cancel': { params: { runId: string }; result: unknown };
  'fix.reject': { params: { runId: string; actionId: string }; result: unknown };
  'fix.resume': { params: { runId: string }; result: unknown };
  'fix.get': { params: { runId: string }; result: FixRun };
  /** SPEC: `FixRun[]`; também aceita `{ runs: FixRun[] }` (ver `listOf`). */
  'fix.list': { params: { crashId?: string }; result: FixRun[] | { runs: FixRun[] } };
  'health.disks': { params: undefined; result: DiskHealth[] | { disks: DiskHealth[] } };
  'health.memtest.schedule': { params: { restartNow?: boolean } & Consent; result: OkMessage };
  'health.memtest.results': { params: undefined; result: MemtestResults };
  'gamemode.status': { params: undefined; result: GameModeStatus };
  'gamemode.apply': { params: { items: string[]; closeApps?: string[] } & Consent; result: GameModeResult };
  'gamemode.revert': { params: undefined; result: GameModeResult };
  'startup.list': { params: undefined; result: StartupItem[] | { items: StartupItem[] } };
  'startup.setEnabled': { params: { id: string; enabled: boolean }; result: unknown };
  'net.ping': { params: { targets?: string[] }; result: PingResult[] | { results: PingResult[] } };
  'net.dns.benchmark': { params: undefined; result: DnsBenchmark };
  'net.dns.set': { params: { provider: DnsProvider | 'auto' } & Consent; result: OkMessage };
  'net.speedtest': { params: undefined; result: SpeedTestResult };
  'net.speedtest.history': { params: undefined; result: { results: SpeedTestResult[] } };
  'routes.servers': { params: { process?: string }; result: GameServers };
  'routes.ping': { params: { ip: string; process?: string }; result: RoutePing };
  'routes.trace': { params: { ip: string }; result: RouteTrace };
  'routes.forget': { params: { process: string; ip?: string }; result: { ok: boolean } };
  'actions.list': { params: undefined; result: ActionRecord[] | { actions: ActionRecord[] } };
  'actions.undo': { params: { id: string } & Consent; result: OkMessage };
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
  // v2
  'fix.update': FixRun;
  'gpu.ddu.done': { ok: boolean; message: string };
  'net.progress': NetProgress;
  'net.speed': SpeedProgress;
  'routes.progress': NetProgress;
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
  /**
   * full: interface elevada (legado); monitor: monitor elevado pelo pipe; limited: sem o monitor
   * (sensores que exigem administrador ficam indisponíveis até concluir a configuração).
   */
  mode?: 'full' | 'monitor' | 'limited';
}

/** Configuração do overlay mantida pelo shell Rust. */
/** Aparência do overlay. Cores em #RRGGBB; labelColor 'auto' = uma cor por métrica. */
export interface OverlayStyle {
  textColor: string;
  labelColor: string;
  bgColor: string;
  /** 0 = sem fundo; 100 = opaco */
  bgOpacity: number;
  /** tamanho do texto em % (80–160) */
  scale: number;
  /** contorno escuro no texto */
  shadow: boolean;
}

export interface OverlayConfig {
  style?: OverlayStyle | null;
  hotkey: string;
  position: OverlayPosition;
  items: OverlayItem[];
  useRtss: boolean;
  rtssRunning: boolean;
}
