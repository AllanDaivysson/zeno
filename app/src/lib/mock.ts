// Mock do serviço para desenvolvimento da UI sem o sidecar (somente `vite` com VITE_MOCK=1).
// Este módulo só é importado dinamicamente atrás de `import.meta.env.DEV`, então não entra no
// build de produção. Os dados simulam o PC de teste (i5-9400F, RX 5500 XT, 16 GB).
import type {
  ActionRecord,
  CrashEvent,
  DnsProvider,
  FixRun,
  FixStep,
  GameModeItem,
  StartupItem,
  DriverDevice,
  GameFrame,
  GameSession,
  HistoryMetric,
  Methods,
  OverlayConfig,
  SensorFrame,
  Settings,
  SvcStatus,
  SystemInfo
} from '../types';
import type { Host, Unlisten } from './host';
import { checkConsent } from './consent';

type Listener<T> = (v: T) => void;

const rand = (a: number, b: number): number => a + Math.random() * (b - a);
const wobble = (prev: number, step: number, lo: number, hi: number): number => Math.min(hi, Math.max(lo, prev + rand(-step, step)));

const SYSTEM: SystemInfo = {
  os: 'Windows 11 Home',
  osBuild: '26300.1000',
  hostname: 'DESKTOP-ZENO',
  uptimeSec: 3 * 3600 + 17 * 60,
  cpu: { name: 'Intel Core i5-9400F', cores: 6, threads: 6, baseClockMhz: 2900 },
  gpus: [{ name: 'AMD Radeon RX 5500 XT', vendor: 'amd', vramMb: 8192, driverVersion: '32.0.21025.10016', driverDate: '2025-09-18T00:00:00Z' }],
  ram: {
    totalMb: 16384,
    modules: [
      { capacityMb: 8192, speedMhz: 2666, manufacturer: 'Kingston' },
      { capacityMb: 8192, speedMhz: 2666, manufacturer: 'Kingston' }
    ]
  },
  motherboard: { manufacturer: 'ASRock', product: 'B365M-HDV', biosVersion: 'P4.30' },
  disks: [
    { model: 'Kingston NV2 500GB', sizeGb: 500, type: 'NVMe' },
    { model: 'Seagate ST1000DM010', sizeGb: 1000, type: 'HDD' }
  ],
  powerPlan: 'Alto desempenho'
};

function crashes(): CrashEvent[] {
  const now = Date.now();
  const iso = (hoursAgo: number): string => new Date(now - hoursAgo * 3600_000).toISOString();
  return [
    {
      id: 'c1',
      time: iso(5),
      kind: 'gpu_driver_reset',
      title: 'Driver de vídeo parou de responder e foi recuperado',
      severity: 'warning',
      code: '0x00000141',
      module: 'amdkmdag.sys',
      source: 'EventLog System/4101',
      summary: 'O driver da placa de vídeo AMD travou durante um jogo e o Windows o reiniciou. A GPU estava a 83 °C pouco antes.',
      causes: ['Driver de vídeo desatualizado ou corrompido', 'Overclock instável na GPU', 'Temperatura alta da GPU'],
      solutions: [
        'Atualize o driver pelo AMD Software Adrenalin',
        'Remova qualquer overclock/undervolt da GPU',
        'Limpe a poeira e verifique as ventoinhas da placa de vídeo'
      ],
      raw: 'Display driver amdkmdag stopped responding and has successfully recovered.'
    },
    {
      id: 'c2',
      time: iso(52),
      kind: 'bsod',
      title: 'Tela azul: IRQL_NOT_LESS_OR_EQUAL',
      severity: 'critical',
      code: '0x0000000A',
      module: 'rtwlane.sys',
      source: 'Minidump C:\\Windows\\Minidump\\120526-9843-01.dmp',
      summary: 'O Windows parou porque um driver acessou memória de forma inválida. O módulo culpado parece ser o driver de rede Wi-Fi Realtek.',
      causes: ['Driver de rede com defeito', 'Memória RAM instável (XMP/overclock)'],
      solutions: ['Atualize o driver de rede Realtek', 'Desative o XMP na BIOS para testar', 'Rode o Diagnóstico de Memória do Windows'],
      raw: 'BugCheck 0000000A, {0000000000000000, 0000000000000002, 0000000000000000, fffff8023a1b2c3d}'
    },
    {
      id: 'c3',
      time: iso(190),
      kind: 'app_crash',
      title: 'Aplicativo fechou inesperadamente: Discord.exe',
      severity: 'info',
      module: 'ntdll.dll',
      source: 'EventLog Application/1000',
      summary: 'O Discord fechou sozinho por um erro interno.',
      causes: ['Erro do próprio aplicativo', 'Arquivos do aplicativo corrompidos'],
      solutions: ['Atualize o Discord', 'Reinstale o aplicativo se o erro se repetir'],
      raw: 'Faulting application name: Discord.exe, version: 1.0.9175.0'
    }
  ];
}

function drivers(): DriverDevice[] {
  return [
    {
      category: 'gpu',
      deviceName: 'AMD Radeon RX 5500 XT',
      manufacturer: 'Advanced Micro Devices, Inc.',
      hardwareId: 'PCI\\VEN_1002&DEV_7340',
      installedVersion: '32.0.21025.10016',
      installedDate: '2025-09-18T00:00:00Z',
      status: 'update_available',
      updates: [
        { updateId: 'winget:AMD.AMDSoftwareCloudEdition', title: 'AMD Software: Adrenalin Edition (software oficial do fabricante)', version: null, source: 'winget', sizeMb: null, recommended: false },
        { updateId: 'wu-3f2a', title: 'Advanced Micro Devices, Inc. - Display - 32.0.21030.2001', version: '32.0.21030.2001', source: 'windows_update', sizeMb: 512.4, recommended: false }
      ],
      notes: 'O driver AMD mais novo vem pelo AMD Software Adrenalin, que também traz otimizações para jogos.'
    },
    {
      category: 'network',
      deviceName: 'Realtek PCIe GbE Family Controller',
      manufacturer: 'Realtek',
      hardwareId: 'PCI\\VEN_10EC&DEV_8168',
      installedVersion: '10.68.815.2023',
      installedDate: '2023-08-15T00:00:00Z',
      status: 'update_available',
      updates: [{ updateId: 'wu-91bc', title: 'Realtek - Net - 10.75.1120.2025', version: '10.75.1120.2025', source: 'windows_update', sizeMb: 2.1, recommended: true }],
      notes: ''
    },
    {
      category: 'chipset',
      deviceName: 'Intel(R) 300 Series Chipset Family LPC Controller',
      manufacturer: 'INTEL',
      hardwareId: 'PCI\\VEN_8086&DEV_A3C8',
      installedVersion: '10.1.18.6',
      installedDate: '2021-03-02T00:00:00Z',
      status: 'up_to_date',
      updates: [],
      notes: ''
    },
    {
      category: 'audio',
      deviceName: 'Realtek High Definition Audio',
      manufacturer: 'Realtek',
      hardwareId: 'HDAUDIO\\FUNC_01&VEN_10EC&DEV_0887',
      installedVersion: '6.0.9235.1',
      installedDate: null,
      status: 'unknown',
      updates: [],
      notes: 'Não foi possível confirmar se há versão mais nova.'
    },
    {
      category: 'other',
      deviceName: 'Intel - System - 2130.1.16.1',
      manufacturer: 'Intel',
      hardwareId: '',
      installedVersion: '',
      installedDate: null,
      status: 'update_available',
      updates: [{ updateId: 'wu-77aa', title: 'Intel - System - 2130.1.16.1', version: '2130.1.16.1', source: 'windows_update', sizeMb: 0.3, recommended: true }],
      notes: 'Atualização oferecida pelo Windows Update para um dispositivo que não aparece no inventário (pode estar desconectado ou sem driver).'
    },
    {
      category: 'storage',
      deviceName: 'Controlador NVM Express padrão',
      manufacturer: 'Microsoft',
      hardwareId: 'PCI\\VEN_2646&DEV_5017',
      installedVersion: '10.0.26300.1000',
      installedDate: '2006-06-21T00:00:00Z',
      status: 'up_to_date',
      updates: [],
      notes: ''
    }
  ];
}

function sessions(): GameSession[] {
  const mk = (id: string, process: string, hoursAgo: number, minutes: number, base: number): GameSession => {
    const start = Date.now() - hoursAgo * 3600_000;
    const timeline = Array.from({ length: 120 }, (_, i) => ({
      t: Math.round((i * minutes * 60) / 120),
      fps: Math.round(base + Math.sin(i / 7) * 12 + rand(-6, 6)),
      cpuLoad: Math.round(rand(45, 80)),
      gpuLoad: Math.round(rand(85, 99))
    }));
    return {
      id,
      process,
      startedAt: new Date(start).toISOString(),
      endedAt: new Date(start + minutes * 60_000).toISOString(),
      durationSec: minutes * 60,
      avgFps: base,
      fps1Low: Math.round(base * 0.68),
      fps01Low: Math.round(base * 0.51),
      maxCpuTempC: 74,
      maxGpuTempC: 81,
      timeline
    };
  };
  return [mk('s1', 'cs2.exe', 3, 47, 164), mk('s2', 'eldenring.exe', 26, 95, 58), mk('s3', 'RocketLeague.exe', 70, 31, 141)];
}

export function createMockHost(): Host {
  const messageListeners = new Set<Listener<unknown>>();
  const statusListeners = new Set<Listener<SvcStatus>>();
  const overlayStateListeners = new Set<Listener<boolean>>();
  const overlayConfigListeners = new Set<Listener<OverlayConfig>>();
  const overlayNoticeListeners = new Set<Listener<string>>();
  const emit = (msg: unknown): void => messageListeners.forEach((l) => l(msg));
  const event = (name: string, data: unknown): void => emit({ event: name, data });
  const add = <T>(set: Set<Listener<T>>, cb: Listener<T>): Promise<Unlisten> => {
    set.add(cb);
    return Promise.resolve(() => {
      set.delete(cb);
    });
  };

  let settings: Settings = {
    alerts: { enabled: true, cpuTempLimit: 90, gpuTempLimit: 85 },
    historyEnabled: true,
    overlay: { hotkey: 'Shift+F10', position: 'top-left', useRtss: false, items: ['fps', 'frametime', 'cpu', 'gpu', 'temps'], style: { textColor: '#F2F2F2', labelColor: 'auto', bgColor: '#0A0A10', bgOpacity: 62, scale: 100, shadow: true } },
    autostart: false,
    theme: 'light',
    aiKeySet: false,
    aiAutoSafeActions: false
  };
  let overlayConfig: OverlayConfig = { ...settings.overlay, rtssRunning: false };
  let overlayActive = false;
  let autostart = false;
  let capturing = location.pathname.includes('overlay');
  let gameStart = Date.now();
  let snapshots = 0;
  let restoreAttempts = 0;
  const st = { cpu: 22, cpuT: 48, gpu: 8, gpuT: 44, ram: 7400, down: 120, up: 30, fps: 150 };

  const frame = (): SensorFrame => {
    const gaming = capturing;
    st.cpu = wobble(st.cpu, 6, gaming ? 45 : 4, gaming ? 85 : 45);
    st.gpu = wobble(st.gpu, 8, gaming ? 80 : 1, gaming ? 99 : 30);
    st.cpuT = wobble(st.cpuT, 1.2, 38, gaming ? 78 : 58);
    st.gpuT = wobble(st.gpuT, 1, 36, gaming ? 82 : 55);
    st.ram = wobble(st.ram, 120, 6200, 11800);
    st.down = Math.max(0, wobble(st.down, 400, 0, 48_000));
    st.up = Math.max(0, wobble(st.up, 80, 0, 6000));
    return {
      t: new Date().toISOString(),
      cpu: {
        loadPct: st.cpu,
        tempC: st.cpuT,
        clockMhz: 3900 + rand(-200, 100),
        powerW: 18 + st.cpu * 0.5,
        perCoreLoad: Array.from({ length: 6 }, () => Math.min(100, Math.max(0, st.cpu + rand(-20, 20))))
      },
      gpu: {
        name: 'AMD Radeon RX 5500 XT',
        loadPct: st.gpu,
        tempC: st.gpuT,
        hotspotC: st.gpuT + 9,
        coreClockMhz: gaming ? 1845 + rand(-30, 20) : 450 + rand(-50, 50),
        memClockMhz: gaming ? 1750 : 200,
        vramUsedMb: gaming ? 5400 + rand(-200, 200) : 900,
        vramTotalMb: 8192,
        powerW: 15 + st.gpu * 1.05,
        fanRpm: gaming ? 1900 + rand(-60, 60) : 0
      },
      ram: { usedMb: st.ram, totalMb: 16384, loadPct: (st.ram / 16384) * 100, clockMhz: 1333 },
      disks: [
        { name: 'C: Kingston NV2 500GB', usedPct: 71.4, tempC: 41 + rand(-1, 1), activityPct: rand(0, 12) },
        { name: 'D: Seagate ST1000DM010', usedPct: 88.2, tempC: null, activityPct: rand(0, 3) }
      ],
      net: { downKbps: st.down, upKbps: st.up },
      sensorsAvailable: true
    };
  };

  setInterval(() => {
    const f = frame();
    event('sensors', f);
    if (capturing && Date.now() - gameStart > 2000) {
      st.fps = wobble(st.fps, 10, 110, 190);
      const g: GameFrame = {
        process: 'cs2.exe',
        pid: 12844,
        fps: st.fps,
        frameTimeMs: 1000 / st.fps + rand(-0.4, 0.8),
        fps1Low: st.fps * 0.7,
        fps01Low: st.fps * 0.52,
        cpuLoadPct: f.cpu.loadPct,
        cpuTempC: f.cpu.tempC,
        cpuClockMhz: f.cpu.clockMhz,
        gpuLoadPct: f.gpu?.loadPct ?? null,
        gpuTempC: f.gpu?.tempC ?? null,
        gpuCoreClockMhz: f.gpu?.coreClockMhz ?? null,
        gpuMemClockMhz: f.gpu?.memClockMhz ?? null,
        vramUsedMb: f.gpu?.vramUsedMb ?? null,
        ramUsedMb: f.ram.usedMb,
        ramClockMhz: f.ram.clockMhz
      };
      event('game', g);
    }
  }, 1000);

  const history = (metric: HistoryMetric, hours: number): { t: string; v: number }[] => {
    const n = Math.min(600, hours * 60);
    const now = Date.now();
    const span = hours * 3600_000;
    const base: Record<HistoryMetric, [number, number]> = {
      cpuTemp: [52, 10],
      gpuTemp: [50, 14],
      cpuLoad: [25, 20],
      gpuLoad: [20, 30],
      ramLoad: [52, 8]
    };
    const [b, amp] = base[metric];
    return Array.from({ length: n }, (_, i) => ({
      t: new Date(now - span + (i * span) / n).toISOString(),
      v: Math.max(0, b + Math.sin(i / 23) * amp + rand(-3, 3))
    }));
  };

  const progress = async (stages: [string, string][], totalMs: number): Promise<void> => {
    for (let i = 0; i < stages.length; i++) {
      const [stage, message] = stages[i] ?? ['', ''];
      event('drivers.progress', { stage, percent: Math.round((i / stages.length) * 100), message });
      await new Promise((r) => setTimeout(r, totalMs / stages.length));
    }
  };

  // ---- v2 -----------------------------------------------------------------------------------
  const sleep = (ms: number): Promise<void> => new Promise((r) => setTimeout(r, ms));
  const nowIso = (): string => new Date().toISOString();
  let actionSeq = 0;
  const actions: ActionRecord[] = [
    { id: 'a0', time: new Date(Date.now() - 86_400_000).toISOString(), origin: 'user', action: 'startup.setEnabled', title: 'Desativou "Steam" na inicialização', result: 'ok', undoable: true }
  ];
  const logAction = (origin: 'user' | 'ai', action: string, title: string, undoable = true): void => {
    actions.unshift({ id: `a${++actionSeq}`, time: nowIso(), origin, action, title, result: 'ok', undoable });
  };
  let dduDownloaded = false;
  let dduPending = false;
  let dns: DnsProvider | 'dhcp' = 'dhcp';
  const gameItems: GameModeItem[] = [
    { id: 'ultimatePowerPlan', active: false, supported: true, requiresRestart: false, undoable: true, state: 'Plano atual: Alto desempenho' },
    { id: 'windowsGameMode', active: true, supported: true, requiresRestart: false, undoable: true, state: 'Ligado' },
    { id: 'hags', active: false, supported: true, requiresRestart: true, undoable: true, state: 'Desligado' },
    {
      id: 'closeBackgroundApps',
      active: false,
      supported: true,
      requiresRestart: false,
      undoable: false,
      apps: [
        { process: 'chrome.exe', name: 'Google Chrome', memoryMb: 1840, count: 23 },
        { process: 'Discord.exe', name: 'Discord', memoryMb: 420, count: 6 },
        { process: 'OneDrive.exe', name: 'Microsoft OneDrive', memoryMb: 95, count: 1 }
      ]
    },
    { id: 'clearShaderCache', active: false, supported: true, requiresRestart: false, undoable: false, state: '1,2 GB em cache' },
    { id: 'disableXboxGameBarCapture', active: false, supported: true, requiresRestart: false, undoable: true, state: 'Captura ligada' }
  ];
  const startup: StartupItem[] = [
    { id: 'hkcu:Discord', name: 'Discord', publisher: 'Discord Inc.', command: '"C:\\Users\\Zeno\\AppData\\Local\\Discord\\Update.exe" --processStart Discord.exe', location: 'HKCU Run', enabled: true, impact: 'alto', impactSource: 'tempo de carga no último boot', signed: true },
    { id: 'hkcu:Steam', name: 'Steam', publisher: 'Valve Corp.', command: '"C:\\Program Files (x86)\\Steam\\steam.exe" -silent', location: 'HKCU Run', enabled: false, impact: 'médio', impactSource: null, signed: true },
    { id: 'hklm:SecurityHealth', name: 'Windows Security notification icon', publisher: 'Microsoft Corporation', command: '%windir%\\system32\\SecurityHealthSystray.exe', location: 'HKLM Run', enabled: true, impact: 'baixo', impactSource: null, signed: true },
    { id: 'folder:Updater.lnk', name: 'Updater', publisher: null, command: 'C:\\Users\\Zeno\\AppData\\Roaming\\Updater\\upd.exe', location: 'Pasta Inicializar', enabled: true, impact: null, impactSource: null, signed: false }
  ];
  const runs = new Map<string, FixRun>();
  const pushStep = (run: FixRun, step: Omit<FixStep, 'time'>): void => {
    run.steps.push({ ...step, time: nowIso() });
    event('fix.update', structuredClone(run));
  };
  const setStep = (run: FixRun, actionId: string, patch: Partial<FixStep>): void => {
    const st = run.steps.find((x) => x.actionId === actionId);
    if (st) Object.assign(st, patch);
    event('fix.update', structuredClone(run));
  };
  const finishRun = async (run: FixRun): Promise<void> => {
    await sleep(1500);
    if (run.status === 'cancelled') return;
    run.status = 'done';
    run.endedAt = nowIso();
    run.summary =
      '## Resultado\nOs arquivos do sistema estão íntegros e o driver da **RX 5500 XT** foi reinstalado.\n\n- Se a tela voltar a piscar, teste com apenas um pente de RAM.\n- Mantenha a GPU abaixo de **85 °C**.';
    event('fix.update', structuredClone(run));
  };
  const driveRun = async (run: FixRun): Promise<void> => {
    pushStep(run, { actionId: 's1', kind: 'thought', title: 'O erro 0x141 indica que o driver de vídeo travou. Vou conferir os arquivos do sistema e o histórico do driver.', state: 'done' });
    await sleep(1200);
    // SFC altera arquivos do Windows: risco moderado, sempre pede aprovação (independe de aiAutoSafeActions).
    pushStep(run, { actionId: 's2', kind: 'action', tool: 'run_sfc', title: 'Verificar e reparar arquivos do Windows (SFC)', detail: 'Verifica e repara arquivos do sistema que possam estar corrompidos.', risk: 'moderate', state: 'pending_approval' });
    run.status = 'waiting_approval';
    event('fix.update', structuredClone(run));
  };
  const runSfc = async (run: FixRun): Promise<void> => {
    await sleep(2500);
    setStep(run, 's2', { state: 'ok', output: 'A Proteção de Recursos do Windows não encontrou violações de integridade.' });
    logAction('ai', 'run_sfc', 'IA: verificou os arquivos do sistema (sfc)', false);
    await askRollback(run);
  };
  const askRollback = async (run: FixRun): Promise<void> => {
    await sleep(800);
    run.status = 'waiting_approval';
    pushStep(run, { actionId: 's3', kind: 'action', tool: 'gpu_install_version', title: 'Reinstalar o driver AMD 25.9.1 (versão anterior, estava estável)', detail: 'Cria um ponto de restauração antes. A tela pode piscar durante a instalação.', risk: 'critical', state: 'pending_approval' });
  };

  type Handler = (params: never) => Promise<unknown> | unknown;
  const handlers: { [M in keyof Methods]: Handler } = {
    'system.info': () => SYSTEM,
    'sensors.snapshot': () => {
      if (snapshots++ === 0) throw { code: 'sensors_starting', message: 'Os sensores ainda estão inicializando. Tente novamente em alguns segundos.' };
      return frame();
    },
    'sensors.history': (p: Methods['sensors.history']['params']) => ({ points: history(p.metric, p.hours) }),
    'crashes.list': () => ({ events: crashes() }),
    'crashes.explainAi': async () => {
      if (!settings.aiKeySet) throw { code: 'ai_not_configured', message: 'Configure a chave da API Claude em Ajustes.' };
      await new Promise((r) => setTimeout(r, 2500));
      return {
        markdown:
          '## O que aconteceu\nO driver da sua **RX 5500 XT** travou e o Windows o reiniciou (TDR).\n\n## Como resolver\n1. Atualize o driver pelo `AMD Software Adrenalin`.\n2. Remova overclocks da GPU.\n3. Monitore a temperatura — acima de **85 °C** pode causar travamentos.\n\n> Se o problema continuar, teste a placa em outro slot PCIe.'
      };
    },
    'drivers.scan': async () => {
      await progress(
        [
          ['inventory', 'Lendo os drivers instalados…'],
          ['windows_update', 'Procurando atualizações no Windows Update…'],
          ['winget', 'Verificando pacotes dos fabricantes…']
        ],
        4500
      );
      event('drivers.progress', { stage: 'done', percent: 100, message: 'Análise concluída' });
      return { devices: drivers(), scannedAt: new Date().toISOString() };
    },
    'drivers.install': async (p: Methods['drivers.install']['params']) => {
      const stages: [string, string][] = [];
      if (p.createRestorePoint) {
        event('drivers.progress', { stage: 'restore_point', percent: 2, message: 'Criando ponto de restauração do sistema...' });
        await new Promise((r) => setTimeout(r, 1200));
        if (restoreAttempts++ === 0)
          throw {
            code: 'restore_point_failed',
            message: 'A Proteção do Sistema está desativada na unidade C:. Para instalar mesmo assim, desmarque "Criar ponto de restauração".'
          };
      }
      for (const id of p.updateIds) stages.push(['install', `Instalando ${id}…`]);
      await progress(stages, 1500 * stages.length);
      return {
        results: p.updateIds.map((updateId, i) => ({
          updateId,
          ok: i !== 1,
          rebootRequired: i === 0,
          message: i !== 1 ? 'Instalado com sucesso.' : 'Falha no download (0x80240022).'
        }))
      };
    },
    'games.start': () => {
      if (!capturing) gameStart = Date.now();
      capturing = true;
      return { ok: true };
    },
    'games.stop': () => {
      capturing = false;
      return { ok: true };
    },
    'games.sessions': () => ({ sessions: sessions() }),
    'games.art': (p: Methods['games.art']['params']) => ({
      items: p.processes.map((process) => ({ process, name: { 'cs2.exe': 'Counter-Strike 2', 'eldenring.exe': 'ELDEN RING', 'RocketLeague.exe': 'Rocket League' }[process] ?? null, exePath: null, icon: null, banner: null, store: null }))
    }),
    'rtss.status': () => ({ installed: true, running: false, path: 'C:\Program Files (x86)\RivaTuner Statistics Server' }),
    'rtss.setEnabled': (p: Methods['rtss.setEnabled']['params']) => {
      if (p.enabled) throw { code: 'rtss_not_running', message: 'O RivaTuner Statistics Server está instalado, mas não está em execução. Abra o RTSS e tente novamente.' };
      return { ok: true };
    },
    'settings.get': () => settings,
    'settings.set': (p: Methods['settings.set']['params']) => {
      const { aiKey, ...rest } = p;
      settings = { ...settings, ...rest };
      if (aiKey !== undefined) settings.aiKeySet = aiKey.length > 0;
      return settings;
    },
    'app.ping': () => ({ version: '0.1.0-mock' }),
    'app.installMonitor': () => ({ ok: true, message: 'Mock: monitor do Zeno configurado.' }),
    // ---- v2 ---------------------------------------------------------------------------------
    'gpu.versions': async () => {
      await sleep(1200);
      return {
        gpu: { name: 'AMD Radeon RX 5500 XT', vendor: 'amd', installedVersion: '25.9.1' },
        versions: [
          { id: 'vendor:25.11.1', version: '25.11.1', wddmVersion: '32.0.21030.2001', releaseDate: '2025-11-12', source: 'vendor', installable: false, url: 'https://www.amd.com/en/support/downloads/drivers.html', notes: 'Versão recomendada mais nova.' },
          { id: 'local:oem42.inf', version: '25.9.1', wddmVersion: '32.0.21025.10016', releaseDate: '2025-09-18', source: 'local', installable: true, url: null, notes: 'Instalada agora.' },
          { id: 'local:oem17.inf', version: '25.6.1', wddmVersion: '32.0.21013.1000', releaseDate: '2025-06-03', source: 'local', installable: true, url: null, notes: 'Já está no PC (DriverStore).' }
        ],
        vendorError: null
      };
    },
    'gpu.installVersion': async (p: Methods['gpu.installVersion']['params']) => {
      await progress([['restore_point', 'Criando ponto de restauração…'], ['install', 'Instalando o driver…']], 3000);
      logAction('user', 'gpu.installVersion', `Instalou o driver de vídeo ${p.id.split(':')[1] ?? p.id}`);
      return { ok: true, rebootRequired: true, message: 'Driver instalado. Reinicie o PC para concluir.' };
    },
    'gpu.ddu.status': () => ({ pending: dduPending, downloaded: dduDownloaded, version: dduDownloaded ? '18.1.3.5' : null, path: dduDownloaded ? 'C:\\ProgramData\\Zeno\\ddu\\Display Driver Uninstaller.exe' : null }),
    'gpu.ddu.prepare': async () => {
      await progress([['download', 'Baixando o DDU do site oficial…'], ['verify', 'Conferindo a assinatura digital…']], 3000);
      dduDownloaded = true;
      return { downloaded: true, version: '18.1.3.5', path: 'C:\\ProgramData\\Zeno\\ddu\\Display Driver Uninstaller.exe' };
    },
    'gpu.ddu.run': (p: Methods['gpu.ddu.run']['params']) => {
      logAction('user', 'gpu.ddu.run', `Agendou a remoção limpa do driver ${p.vendor.toUpperCase()} (DDU) no Modo Seguro`, false);
      dduPending = !p.restartNow;
      return { ok: true, message: p.restartNow ? 'O PC vai reiniciar no Modo Seguro.' : 'Tudo pronto. A remoção roda no próximo reinício.' };
    },
    'gpu.ddu.cancel': () => {
      if (!dduPending) return { ok: true, message: 'Não há limpeza do driver agendada.' };
      dduPending = false;
      logAction('user', 'gpu.ddu.cancel', 'Cancelou a limpeza do driver de vídeo agendada', false);
      return { ok: true, message: 'Limpeza cancelada: o PC não vai entrar no Modo Seguro.' };
    },
    'system.restart': () => ({ ok: true, message: 'Mock: o PC reiniciaria agora.' }),
    'fix.start': (p: Methods['fix.start']['params']) => {
      if (!settings.aiKeySet) throw { code: 'ai_not_configured', message: 'Configure a chave da API Claude em Ajustes.' };
      const run: FixRun = { runId: `r${runs.size + 1}`, crashId: p.crashId, status: 'running', startedAt: nowIso(), endedAt: null, summary: null, steps: [] };
      runs.set(run.runId, run);
      void driveRun(run);
      return { runId: run.runId };
    },
    'fix.approve': (p: Methods['fix.approve']['params']) => {
      const run = runs.get(p.runId);
      if (!run) throw { code: 'not_found', message: 'Execução não encontrada.' };
      run.status = 'running';
      if (!p.approved) {
        setStep(run, p.actionId, { state: 'rejected' });
        void finishRun(run);
        return { ok: true };
      }
      setStep(run, p.actionId, { state: 'running' });
      if (p.actionId === 's2') {
        void runSfc(run);
        return { ok: true };
      }
      void (async () => {
        await sleep(2500);
        setStep(run, p.actionId, { state: 'ok', output: 'Driver 25.9.1 reinstalado.' });
        logAction('ai', 'gpu_install_version', 'IA: reinstalou o driver de vídeo 25.9.1');
        run.status = 'waiting_manual';
        pushStep(run, { actionId: 's4', kind: 'manual', title: 'Teste com um pente de RAM por vez', detail: 'Desligue o PC, tire um dos pentes e jogue por 30 minutos. Depois troque.', state: 'waiting_user' });
      })();
      return { ok: true };
    },
    'fix.manualDone': (p: Methods['fix.manualDone']['params']) => {
      const run = runs.get(p.runId);
      if (!run) throw { code: 'not_found', message: 'Execução não encontrada.' };
      run.status = 'running';
      setStep(run, p.actionId, { state: p.result });
      void finishRun(run);
      return { ok: true };
    },
    'fix.reject': (p: Methods['fix.reject']['params']) => (handlers['fix.approve'] as (x: Methods['fix.approve']['params']) => unknown)({ ...p, approved: false }),
    'fix.resume': () => ({ ok: true }),
    'fix.cancel': (p: Methods['fix.cancel']['params']) => {
      const run = runs.get(p.runId);
      if (run) {
        run.status = 'cancelled';
        run.endedAt = nowIso();
        event('fix.update', structuredClone(run));
      }
      return { ok: true };
    },
    'fix.get': (p: Methods['fix.get']['params']) => {
      const run = runs.get(p.runId);
      if (!run) throw { code: 'not_found', message: 'Execução não encontrada.' };
      return run;
    },
    'fix.list': (p: Methods['fix.list']['params']) => ({ runs: [...runs.values()].filter((r) => !p.crashId || r.crashId === p.crashId) }),
    'health.disks': async () => {
      await sleep(600);
      return {
        disks: [
          { model: 'Kingston NV2 500GB', type: 'NVMe', sizeGb: 500, healthStatus: 'Healthy', tempC: 41, wearPct: 7, powerOnHours: 6120, readErrors: 0, writeErrors: 0, mediaErrors: 0, unsafeShutdowns: 38, availableSparePct: 100, source: 'NVMe SMART', assessment: 'Saudável. 7% da vida útil usada.' },
          { model: 'Seagate ST1000DM010', type: 'HDD', sizeGb: 1000, healthStatus: 'Warning', tempC: 36, wearPct: null, powerOnHours: 31480, readErrors: 12, writeErrors: 0, mediaErrors: null, unsafeShutdowns: null, availableSparePct: null, source: 'Storage Reliability Counter', assessment: 'Atenção: 12 erros de leitura. Faça backup do que for importante.' }
        ]
      };
    },
    'health.memtest.schedule': (p: Methods['health.memtest.schedule']['params']) => {
      logAction('user', 'health.memtest.schedule', 'Agendou o Diagnóstico de Memória do Windows', false);
      return { ok: true, message: p.restartNow ? 'O PC vai reiniciar para testar a memória.' : 'O teste roda no próximo reinício.' };
    },
    'health.memtest.results': () => ({ lastRun: '2026-12-06T23:16:29.416Z', passed: true, message: 'O Diagnóstico de Memória do Windows não encontrou erros.' }),
    'gamemode.status': () => ({ active: gameItems.some((i) => i.active && i.id !== 'windowsGameMode'), items: structuredClone(gameItems) }),
    'gamemode.apply': async (p: Methods['gamemode.apply']['params']) => {
      await sleep(1500);
      const results = p.items.map((id) => {
        const it = gameItems.find((i) => i.id === id);
        if (it && it.undoable !== false) it.active = true;
        return { id, ok: true, message: id === 'closeBackgroundApps' ? `Fechou ${p.closeApps?.length ?? 0} app(s).` : 'Aplicado.' };
      });
      logAction('user', 'gamemode.apply', 'Ativou o Modo Jogo');
      return { results, rebootRequired: p.items.includes('hags') };
    },
    'gamemode.revert': async () => {
      await sleep(1000);
      for (const it of gameItems) if (it.undoable !== false && it.id !== 'windowsGameMode') it.active = false;
      logAction('user', 'gamemode.revert', 'Desfez o Modo Jogo', false);
      return { results: [{ id: 'all', ok: true, message: 'Configurações anteriores restauradas.' }], rebootRequired: false };
    },
    'startup.list': () => ({ items: structuredClone(startup) }),
    'startup.setEnabled': (p: Methods['startup.setEnabled']['params']) => {
      const it = startup.find((i) => i.id === p.id);
      if (!it) throw { code: 'not_found', message: 'Item não encontrado.' };
      it.enabled = p.enabled;
      logAction('user', 'startup.setEnabled', `${p.enabled ? 'Ativou' : 'Desativou'} "${it.name}" na inicialização`);
      return { ok: true };
    },
    'net.ping': async () => {
      for (let i = 1; i <= 5; i++) {
        event('net.progress', { percent: i * 20, message: `Medindo… (${i}/5)` });
        await sleep(400);
      }
      return {
        results: [
          { target: '1.1.1.1', name: 'Cloudflare', method: 'icmp', avgMs: 14.2, minMs: 12, maxMs: 19, jitterMs: 1.8, lossPct: 0, samples: 20 },
          { target: 'valve-gru', name: 'Steam (São Paulo)', method: 'tcp', avgMs: 22.7, minMs: 19, maxMs: 41, jitterMs: 5.4, lossPct: 0, samples: 20 },
          { target: 'riot-br', name: 'Riot (Brasil)', method: 'tcp', avgMs: null, jitterMs: null, lossPct: 100, samples: 20, error: 'Sem resposta.' }
        ]
      };
    },
    'net.dns.benchmark': async () => {
      await sleep(2000);
      return {
        current: { adapter: 'Ethernet', servers: dns === 'dhcp' ? ['192.168.0.1'] : ['1.1.1.1'], provider: dns },
        results: [
          { provider: 'current', name: 'Atual (roteador)', servers: ['192.168.0.1'], avgMs: 38.5, failures: 0 },
          { provider: 'cloudflare', name: 'Cloudflare', servers: ['1.1.1.1', '1.0.0.1'], avgMs: 11.2, failures: 0 },
          { provider: 'google', name: 'Google', servers: ['8.8.8.8', '8.8.4.4'], avgMs: 16.9, failures: 0 },
          { provider: 'quad9', name: 'Quad9', servers: ['9.9.9.9', '149.112.112.112'], avgMs: 24.1, failures: 1 }
        ]
      };
    },
    'net.dns.set': (p: Methods['net.dns.set']['params']) => {
      dns = p.provider === 'auto' ? 'dhcp' : p.provider;
      logAction('user', 'net.dns.set', p.provider === 'auto' ? 'Voltou o DNS para automático' : `Trocou o DNS para ${p.provider}`);
      return { ok: true, message: 'DNS alterado.' };
    },
    'net.speedtest': async () => {
      for (let i = 0; i <= 20; i++) {
        const phase = i < 2 ? 'latency' : i < 11 ? 'download' : 'upload';
        event('net.speed', { phase, percent: i * 5, mbps: phase === 'latency' ? null : phase === 'download' ? rand(680, 730) : rand(380, 420), message: phase === 'download' ? 'Medindo o download…' : 'Medindo o upload…' });
        await sleep(300);
      }
      return { time: nowIso(), downloadMbps: 721.8, uploadMbps: 402, latencyMs: 18, jitterMs: 2.1, server: 'Cloudflare GRU (São Paulo)', downloadedMb: 887, uploadedMb: 489, error: null };
    },
    'net.speedtest.history': () => ({ results: [] }),
    'routes.servers': (p: Methods['routes.servers']['params']) => ({
      process: p.process ?? null,
      pid: capturing ? 12844 : null,
      watching: true,
      watchError: null,
      live: capturing ? [{ ip: '177.54.144.21', port: 7797, packets: 18342, bytes: 2_400_000, lastSeen: nowIso(), active: true }] : [],
      learned: [{ ip: '18.231.20.14', port: 7777, lastSeen: new Date(Date.now() - 86_400_000).toISOString(), lastPingMs: 31 }]
    }),
    'routes.ping': async (p: Methods['routes.ping']['params']) => {
      await sleep(1500);
      return { ip: p.ip, avgMs: 28.4, minMs: 26, maxMs: 35, jitterMs: 1.9, lossPct: 0, samples: 20 };
    },
    'routes.trace': async (p: Methods['routes.trace']['params']) => {
      for (let i = 1; i <= 8; i++) {
        event('routes.progress', { percent: i * 12, message: `Salto ${i}…` });
        await sleep(250);
      }
      return {
        target: p.ip,
        reached: true,
        hops: [
          { ttl: 1, ip: '192.168.100.1', rttMs: 0.6, lossPct: 0, host: null, zone: 'casa' },
          { ttl: 2, ip: null, rttMs: null, lossPct: null, host: null, zone: null },
          { ttl: 3, ip: '100.122.82.141', rttMs: 2.3, lossPct: 0, host: null, zone: 'provedor' },
          { ttl: 4, ip: '100.122.18.37', rttMs: 6.7, lossPct: 0, host: null, zone: 'provedor' },
          { ttl: 5, ip: '187.16.216.9', rttMs: 9.1, lossPct: 0, host: 'ix-sp.example.net', zone: 'internet' },
          { ttl: 6, ip: '52.93.62.10', rttMs: 27.5, lossPct: 0, host: null, zone: 'internet' },
          { ttl: 7, ip: p.ip, rttMs: 28.4, lossPct: 0, host: null, zone: 'internet' }
        ],
        analysis: 'O maior aumento é no salto 6 (52.93.62.10): +18 ms, no meio do caminho, entre redes. Esse é o tipo de trecho que uma rota alternativa pode evitar.',
        worstHop: 6
      };
    },
    'routes.forget': () => ({ ok: true }),
    'actions.list': () => ({ actions: structuredClone(actions) }),
    'actions.undo': (p: Methods['actions.undo']['params']) => {
      const a = actions.find((x) => x.id === p.id);
      if (!a || !a.undoable || a.undone) throw { code: 'not_undoable', message: 'Esta ação não pode ser desfeita.' };
      a.undone = true;
      return { ok: true, message: 'Ação desfeita.' };
    }
  };

  return {
    async svcSend(json) {
      const req = JSON.parse(json) as { id: number; method: keyof Methods; params?: unknown };
      const handler = handlers[req.method] as ((p: unknown) => unknown) | undefined;
      setTimeout(async () => {
        if (!handler) {
          emit({ id: req.id, error: { code: 'method_not_found', message: `Método desconhecido: ${req.method}.` } });
          return;
        }
        try {
          checkConsent(req.method, req.params);
          emit({ id: req.id, result: await handler(req.params) });
        } catch (e) {
          const err = e as { code?: string; message?: string };
          emit({ id: req.id, error: { code: err.code ?? 'error', message: err.message ?? 'Erro no mock' } });
        }
      }, rand(80, 400));
    },
    svcStatus: async () => ({ state: 'running', attempt: 0, message: null, seq: 1 }),
    onMessage: (cb) => add(messageListeners, cb),
    onStatus: (cb) => add(statusListeners, cb),
    async overlayConfigure(config) {
      overlayConfig = config;
      overlayConfigListeners.forEach((l) => l(config));
    },
    overlayGetConfig: async () => overlayConfig,
    async overlaySetActive(active) {
      overlayActive = active;
      if (active) capturing = true;
      overlayStateListeners.forEach((l) => l(active));
      if (active && overlayConfig.useRtss && overlayConfig.rtssRunning) {
        overlayNoticeListeners.forEach((l) => l('O RTSS não respondeu; o Zeno está usando a própria janela de overlay.'));
      }
    },
    overlayIsActive: async () => overlayActive,
    onOverlayState: (cb) => add(overlayStateListeners, cb),
    onOverlayConfig: (cb) => add(overlayConfigListeners, cb),
    onOverlayNotice: (cb) => add(overlayNoticeListeners, cb),
    async setAutostart(enabled) {
      autostart = enabled;
      return autostart;
    },
    getAutostart: async () => autostart,
    appVersion: async () => '0.1.0-mock',
    async openUrl(url) {
      window.open(url, '_blank', 'noopener');
    }
  };
}
