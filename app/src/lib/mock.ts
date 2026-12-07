// Mock do serviço para desenvolvimento da UI sem o sidecar (somente `vite` com VITE_MOCK=1).
// Este módulo só é importado dinamicamente atrás de `import.meta.env.DEV`, então não entra no
// build de produção. Os dados simulam o PC de teste (i5-9400F, RX 5500 XT, 16 GB).
import type {
  CrashEvent,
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
    overlay: { hotkey: 'Shift+F10', position: 'top-left', useRtss: false, items: ['fps', 'frametime', 'cpu', 'gpu', 'temps'] },
    autostart: false,
    theme: 'light',
    aiKeySet: false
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
    'app.ping': () => ({ version: '0.1.0-mock' })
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
    appVersion: async () => '0.1.0-mock'
  };
}
