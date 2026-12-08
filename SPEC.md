# Zeno — Especificação técnica (contrato entre agentes)

App Windows de monitoramento e otimização de PC. Toda a UI em **português do Brasil**.
Máquina de teste do usuário: Intel i5-9400F, AMD Radeon RX 5500 XT, 16 GB RAM, Windows 11 Home.

## Arquitetura

```
zeno/
  app/          Tauri v2 + React 18 + TypeScript + Vite  (UI + shell Rust)
  service/      .NET 8 console app "Zeno.Service" (C#)  — sidecar
  SPEC.md
```

- O app Tauri roda **sem administrador** (manifest `asInvoker`). O `zeno-service.exe` (self-contained,
  single-file, win-x64, `externalBin`) roda em três modos: monitor elevado só leitura (tarefa agendada, named
  pipe), auxiliar elevado de uma operação (UAC + confirmação nativa) e, com a interface elevada (legado),
  filho stdio com todos os métodos. Detalhes em `docs/ARQUITETURA-PRIVILEGIOS.md`.
- Comunicação: **JSON Lines sobre stdin/stdout** (uma mensagem JSON por linha, UTF-8). stderr = log.
- O shell Rust repassa mensagens para o frontend via evento Tauri `svc://message` e expõe o comando
  `svc_send(json: String)` para o frontend escrever no stdin. Se o sidecar morrer, o Rust o reinicia
  (backoff 1s, 2s, 4s... máx 30s) e emite `svc://status` {state:"restarting"|"running"|"failed"}.
- Wrapper TS no frontend: `request(method, params): Promise<result>` com id incremental e timeout
  (padrão 15s; instalação de driver sem timeout), e `subscribe(event, cb)`.

### Protocolo

Requisição (app → serviço): `{"id": 12, "method": "drivers.scan", "params": {...}}`
Resposta: `{"id": 12, "result": {...}}` ou `{"id": 12, "error": {"code": "string", "message": "pt-BR legível"}}`
Evento (serviço → app, sem id): `{"event": "sensors", "data": {...}}`

Todos os nomes de campo JSON em **camelCase**. Datas em ISO-8601 UTC. Números em unidades SI indicadas.

### Métodos

| method | params | result |
|---|---|---|
| `system.info` | – | `SystemInfo` |
| `sensors.snapshot` | – | `SensorFrame` |
| `sensors.history` | `{ "metric": "cpuTemp"\|"gpuTemp"\|"cpuLoad"\|"gpuLoad"\|"ramLoad", "hours": 1\|6\|24\|168 }` | `{ points: [ {t: ISO, v: number} ] }` (máx ~600 pontos, agregados por média) |
| `crashes.list` | `{ "days": 30 }` | `{ events: CrashEvent[] }` (mais recente primeiro) |
| `crashes.explainAi` | `{ "id": string }` | `{ markdown: string }` — usa a API Claude; erro `ai_not_configured` se sem chave |
| `drivers.scan` | – | `{ devices: DriverDevice[], scannedAt }` (pode levar ~30–90s; emitir eventos `drivers.progress`) |
| `drivers.install` | `{ "updateIds": string[], "createRestorePoint": true }` | `{ results: [{updateId, ok, rebootRequired, message}] }` com eventos `drivers.progress` |
| `games.start` | – | `{ ok }` inicia captura PresentMon |
| `games.stop` | – | `{ ok }` |
| `games.sessions` | – | `{ sessions: GameSession[] }` (sessões gravadas, mais recentes primeiro, máx 50) |
| `rtss.status` | – | `{ installed: bool, running: bool, path?: string }` |
| `rtss.setEnabled` | `{ enabled: bool }` | `{ ok }` |
| `settings.get` | – | `Settings` (a chave da API nunca é retornada; só `aiKeySet: bool`) |
| `settings.set` | `Partial<Settings> & { aiKey?: string }` | `Settings` |
| `app.ping` | – | `{ version }` |

### Eventos

| event | data | frequência |
|---|---|---|
| `sensors` | `SensorFrame` | 1 Hz |
| `game` | `GameFrame` | 1 Hz enquanto a captura está ativa (só quando há um processo apresentando frames) |
| `alert` | `{ kind: "cpuTemp"\|"gpuTemp", value: number, limit: number }` | quando passa o limite (no máx. 1 por tipo a cada 5 min) |
| `crash.new` | `CrashEvent` | quando um novo crash é detectado (EventLog watcher) |
| `drivers.progress` | `{ stage: string, percent: number, message: string }` | durante scan/install |
| `log` | `{ level, message }` | opcional |

### Tipos

```ts
SystemInfo = {
  os: string, osBuild: string, hostname: string, uptimeSec: number,
  cpu: { name: string, cores: number, threads: number, baseClockMhz: number },
  gpus: { name: string, vendor: "nvidia"|"amd"|"intel"|"other", vramMb: number|null, driverVersion: string, driverDate: string|null }[],
  ram: { totalMb: number, modules: { capacityMb: number, speedMhz: number, manufacturer: string }[] },
  motherboard: { manufacturer: string, product: string, biosVersion: string },
  disks: { model: string, sizeGb: number, type: "SSD"|"HDD"|"NVMe"|"Unknown" }[],
  powerPlan: string
}

SensorFrame = {
  t: ISO,
  cpu: { loadPct: number|null, tempC: number|null, clockMhz: number|null, powerW: number|null, perCoreLoad: number[] },
  gpu: { name: string, loadPct: number|null, tempC: number|null, hotspotC: number|null, coreClockMhz: number|null,
         memClockMhz: number|null, vramUsedMb: number|null, vramTotalMb: number|null, powerW: number|null, fanRpm: number|null } | null,
  ram: { usedMb: number, totalMb: number, loadPct: number, clockMhz: number|null },
  disks: { name: string, usedPct: number|null, tempC: number|null, activityPct: number|null }[],
  net: { downKbps: number, upKbps: number },
  sensorsAvailable: boolean,   // false se o driver de baixo nível (PawnIO/ring0) não estiver disponível -> temps null
  sensorsHint?: string         // mensagem pt-BR explicando como habilitar (ex.: instalar PawnIO)
}

GameFrame = {
  process: string, pid: number, fps: number, frameTimeMs: number, fps1Low: number, fps01Low: number,
  cpuLoadPct, cpuTempC, cpuClockMhz, gpuLoadPct, gpuTempC, gpuCoreClockMhz, gpuMemClockMhz,
  vramUsedMb, ramUsedMb, ramClockMhz   // todos number|null
}

GameSession = { id, process, startedAt, endedAt, durationSec, avgFps, fps1Low, fps01Low, maxCpuTempC, maxGpuTempC,
  timeline: { t: number /*seg desde início*/, fps: number, cpuLoad: number|null, gpuLoad: number|null }[] }

CrashEvent = {
  id: string, time: ISO,
  kind: "bsod"|"unexpected_shutdown"|"gpu_driver_reset"|"hardware_error"|"app_crash"|"app_hang",
  title: string,           // pt-BR curto. ex.: "Tela azul: IRQL_NOT_LESS_OR_EQUAL"
  severity: "critical"|"warning"|"info",
  code?: string,           // ex. "0x0000000A"
  module?: string,         // driver/módulo culpado quando conhecido (ex. "amdkmdag.sys", app exe)
  source: string,          // ex. "EventLog System/1001", "Minidump C:\\Windows\\Minidump\\120626-1234-01.dmp"
  summary: string,         // pt-BR: o que aconteceu, em linguagem simples
  causes: string[],        // pt-BR: causas prováveis
  solutions: string[],     // pt-BR: passos de solução, em ordem
  raw: string              // texto bruto do evento (para a IA e para "ver detalhes")
}

DriverDevice = {
  category: "gpu"|"network"|"chipset"|"audio"|"storage"|"other",
  deviceName: string, manufacturer: string, hardwareId: string,
  installedVersion: string, installedDate: string|null,
  status: "up_to_date"|"update_available"|"unknown",
  updates: { updateId: string, title: string, version: string|null, source: "windows_update"|"winget", sizeMb: number|null, recommended: boolean }[],
  notes: string            // pt-BR. ex. dica de performance, ou "O driver AMD mais novo vem pelo AMD Software Adrenalin"
}

Settings = {
  alerts: { enabled: boolean, cpuTempLimit: number /*padrão 90*/, gpuTempLimit: number /*padrão 85*/ },
  historyEnabled: boolean,           // padrão true, retenção 7 dias
  overlay: { hotkey: string /*padrão "Shift+F10"*/, position: "top-left"|"top-right"|"bottom-left"|"bottom-right", useRtss: boolean,
             items: ("fps"|"frametime"|"cpu"|"gpu"|"ram"|"vram"|"temps"|"clocks")[] },
  autostart: boolean,                // gerenciado pelo shell Rust (tarefa agendada) — serviço só guarda
  theme: "light"|"dark"|"system",
  aiKeySet: boolean
}
```

## Serviço C# — detalhes de implementação

- .NET 8, `net8.0-windows`, publicação: `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true`.
  Saída copiada para `app/src-tauri/binaries/zeno-service-x86_64-pc-windows-msvc.exe` (convenção de sidecar Tauri).
- Dados em `%LOCALAPPDATA%\Zeno\` (`zeno.db` SQLite via Microsoft.Data.Sqlite, `settings.json`, `logs\`).
  Chave da API Claude armazenada criptografada com DPAPI (`ProtectedData`, CurrentUser).
- **Sensores**: `LibreHardwareMonitorLib` (NuGet, versão mais recente). Atenção: versões recentes usam **PawnIO**
  em vez de WinRing0 para acesso ring0 (temperatura/clock de CPU Intel). Detectar se está disponível; se não,
  `sensorsAvailable=false` + `sensorsHint` em pt-BR com instrução (`winget install namazso.PawnIO`). GPU AMD funciona via ADL sem ring0.
  Fallbacks sem LHM: carga de CPU via PerformanceCounter, RAM via GlobalMemoryStatusEx, rede via NetworkInterface.
  Atualizar 1 Hz em thread própria; nunca bloquear o loop de stdin.
- **Histórico**: gravar 1 amostra a cada 10s (média) em SQLite; apagar > 7 dias.
- **Alertas**: comparar com limites das Settings; emitir evento `alert` (o app mostra notificação Windows).
- **Crashes**: ler EventLog `System` e `Application`:
  System 41 (Kernel-Power), 6008 (EventLog — desligamento inesperado), 1001 (BugCheck / WER-SystemErrorReporting),
  WHEA-Logger 17/18/19/47, Display 4101 (TDR / reset de driver de vídeo), `LiveKernelEvent` (WER, ex. 141/117 GPU),
  Application 1000 (Application Error), 1002 (Application Hang).
  Também ler `C:\Windows\Minidump\*.dmp`: parse do cabeçalho (assinatura "PAGE" + "DU64", BugCheckCode e 4 parâmetros
  nos offsets do DUMP_HEADER64) para extrair o código. Correlacionar minidump ↔ evento 1001 pelo horário (±2 min) e
  não duplicar. Agrupar 41 + 6008 do mesmo boot como um único evento.
  **Base de conhecimento local** (`KnowledgeBase.cs`) em pt-BR com pelo menos estes códigos de bugcheck:
  0x0A, 0x1A, 0x1E, 0x3B, 0x50, 0x7E, 0x9F, 0xA0, 0xC2, 0xD1, 0xEF, 0x101, 0x116, 0x117, 0x124, 0x133, 0x139, 0x154,
  0x19, 0x7F, 0xBE, 0xFC, 0x1000007E, 0x1000008E, e regras para Kernel-Power 41 sem bugcheck (fonte/PSU/temperatura),
  TDR 4101 (driver de vídeo/overclock/temperatura), WHEA (hardware/overclock/voltagem), app crash (módulo culpado; se o
  módulo for de driver gráfico, sugerir atualizar driver). Usar dados reais da máquina (ex. temperaturas máximas
  registradas no histórico perto do horário) para enriquecer o `summary` quando disponível.
  `EventLogWatcher` para emitir `crash.new` em tempo real.
- **IA (opcional)**: NuGet oficial `Anthropic` (SDK C#). Modelo `claude-opus-5-5`, `MaxTokens = 16000`.
  Prompt em pt-BR com o `CrashEvent` + `SystemInfo` + temperaturas recentes; pedir explicação simples + solução passo a passo
  em markdown. Tratar `stop_reason == "refusal"` e erros (chave inválida → `ai_invalid_key`, rede → `ai_network`).
  Leia `C:\Users\AllanD\AppData\Local\Temp\claude\bundled-skills\2.1.337\b17dc84bca9d513b3d88dd2a2f006be8\claude-api\csharp\claude-api\README.md`
  (seções de Client Initialization, Basic Message Request, Refusal Fallbacks, erros) antes de escrever esse código. Não adivinhe a API do SDK.
- **Drivers**:
  - Inventário: WMI `Win32_PnPSignedDriver` (DeviceClass DISPLAY, NET, SYSTEM/chipset, MEDIA, HDC/SCSIADAPTER), versão/data/fabricante.
  - Atualizações reais: **Windows Update Agent COM API** (`Microsoft.Update.Session`, via `dynamic`/late binding — sem
    referência COM em tempo de build), busca `IsInstalled=0 and Type='Driver'`; associar update ↔ dispositivo pelo
    `DriverHardwareID`/`DriverModel`. Instalar com `UpdateDownloader` + `UpdateInstaller` em thread STA, reportando progresso.
  - Fabricante (performance): para GPU AMD/NVIDIA/Intel, oferecer o pacote do fabricante via **winget** quando existir
    (verificar IDs reais com `winget search` / `winget show` antes de codar — ex. AMD Software Adrenalin, NVIDIA App,
    Intel Driver & Support Assistant). `updateId` para winget = `"winget:<PackageId>"`. Instalar com
    `winget install --id <id> -e --silent --accept-package-agreements --accept-source-agreements`.
    Detectar se já está instalado (`winget list --id`).
  - Antes de instalar: ponto de restauração via WMI `root\default:SystemRestore.CreateRestorePoint` (pode falhar se
    a Proteção do Sistema estiver desativada ou se houve outro ponto nas últimas 24h — reportar em pt-BR e continuar só se o usuário quiser; o app passa `createRestorePoint`).
  - Nunca instalar nada sem chamada explícita de `drivers.install`.
- **Jogos/FPS**: **PresentMon** console (Intel, MIT). Baixar o binário oficial da release mais recente do GitHub
  (`GameTechDev/PresentMon`) durante o build, para `service/tools/PresentMon.exe`, e copiar junto do sidecar como
  recurso do Tauri (`resources`). Verificar as flags reais da versão com `PresentMon.exe --help`.
  Rodar com saída CSV no stdout, sessão nomeada (`--session_name Zeno --stop_existing_session`), sem console.
  Escolher o processo-alvo: o processo da janela em primeiro plano (`GetForegroundWindow` → pid) se estiver apresentando
  frames; senão o que mais apresenta frames. Ignorar dwm.exe, zeno.exe, msedgewebview2.exe e similares.
  Calcular FPS médio da janela de 1s, frametime, 1% low e 0.1% low (janela móvel de 30s). Mesclar com sensores → `GameFrame`.
  Gravar sessão (início quando um jogo aparece por >10s, fim após 15s sem frames) em SQLite.
  Matar o PresentMon ao parar/sair (Job Object para garantir que morra junto com o serviço).
- **RTSS**: se instalado (registro `HKLM\SOFTWARE\WOW6432Node\Unwinder\RTSS` → `InstallDir`, ou caminho padrão) e
  rodando, escrever texto de OSD via **shared memory `RTSSSharedMemoryV2`** (estrutura RTSS_SHARED_MEMORY, slots OSD
  com owner "Zeno"), atualizar 1 Hz com os itens configurados, liberar o slot ao desativar/sair.
- Robustez: cada handler em try/catch → resposta `error` com mensagem pt-BR; nunca derrubar o processo.
  Escrita no stdout serializada por lock (uma linha por mensagem). Encerrar limpo quando stdin fechar.
- Incluir um projeto de testes `service/Zeno.Service.Tests` (xUnit) para: parser de minidump (com bytes sintéticos),
  KnowledgeBase (todos os códigos têm summary/causes/solutions não vazios), cálculo de 1%/0.1% low, parser de linha CSV PresentMon,
  protocolo JSON (roteamento/erros).

## App Tauri — detalhes

- Tauri **v2**, React 18, TypeScript strict, Vite. Sem framework de CSS pesado: CSS próprio com variáveis.
  Gráficos: SVG próprio leve (como no LimiteIA) ou `uplot`. Ícones: `lucide-react`.
- **Visual = igual ao LimiteIA** (`C:\Users\AllanD\Documents\LimiteIA\src\renderer\styles.css` e `index.html` — leia):
  tema claro padrão (fundo `#f3f1fb` com gradientes radiais suaves verde-água/lilás), cards brancos raio 20px com sombra
  suave, header com logo em quadrado arredondado com gradiente roxo (`#8b7cf6 → #6d5ce8`), nome "Zeno", **abas em pílula
  no topo** (fundo branco, aba ativa `--accent-soft` com texto `--accent`), botões pill, fonte Inter (`@fontsource/inter`),
  barras finas com status verde/amarelo/vermelho, badges com bolinha, tema escuro alternável (mesmas variáveis do LimiteIA).
  Copie as variáveis CSS do LimiteIA. Logo própria do Zeno (SVG simples, não copiar o logo do LimiteIA).
- Abas: **Painel** | **Jogos** | **Crashes** | **Drivers** | **Ajustes**.
  - Painel: cards CPU (uso, temp, clock, potência, mini-gráfico por núcleo), GPU (uso, temp, hotspot, clocks, VRAM, fan),
    RAM (uso, clock), Discos, Rede; gráficos de linha dos últimos 60s (ao vivo) e seletor de histórico 1h/6h/24h/7d;
    faixa de info do sistema (CPU, GPU, RAM, placa-mãe, plano de energia, uptime). Banner se `sensorsAvailable=false`.
  - Jogos: botão iniciar/parar captura; ao vivo: FPS grande, frametime, 1%/0.1% low, gráfico de FPS e frametime,
    CPU/GPU uso/temp/clock, RAM/VRAM; configuração do overlay (atalho, posição, itens, usar RTSS + status RTSS);
    lista de sessões gravadas com resumo e gráfico.
  - Crashes: lista (badge de severidade, título, data) + painel de detalhe: "O que aconteceu", "Causas prováveis",
    "Como resolver" (passos numerados), módulo/código, "Ver detalhes técnicos" (raw), botão "Explicar com IA" (se chave
    configurada; senão link para Ajustes). Estado vazio amigável ("Nenhum crash nos últimos 30 dias 🎉" sem emoji, usar ícone).
  - Drivers: botão "Analisar meu PC" com progresso; tabela/cards por categoria com versão instalada, status, atualizações
    disponíveis com checkbox; "Instalar selecionados" → modal de confirmação (lista + checkbox "Criar ponto de
    restauração (recomendado)" marcado) → progresso → resultado (+ aviso de reinício se necessário).
  - Ajustes: tema, alertas (limites), histórico, iniciar com o Windows, chave da API Claude (campo senha, salvar/remover),
    overlay, sobre.
- **Overlay**: segunda janela Tauri `overlay` (label `overlay`) — `transparent`, `decorations:false`, `alwaysOnTop`,
  `skipTaskbar`, `shadow:false`, `focus:false`, ignora cursor (`set_ignore_cursor_events(true)`), posicionada no canto
  configurado do monitor principal. Rota/entry própria (`overlay.html`) com texto compacto estilo Afterburner (fundo
  semitransparente escuro, fonte mono, cores por métrica). Atalho global (`tauri-plugin-global-shortcut`) alterna
  mostrar/ocultar; quando o overlay é mostrado, iniciar captura de jogos automaticamente se não estiver ativa.
  Se `useRtss` e RTSS rodando, chamar `rtss.setEnabled`.
- **Bandeja**: ícone na bandeja (tray) com menu Abrir / Mostrar overlay / Sair. Fechar a janela principal → minimiza
  para a bandeja (o monitoramento de crashes/alertas continua).
- **Notificações**: `tauri-plugin-notification` para eventos `alert` e `crash.new`.
- **Iniciar com o Windows**: como o app requer admin, usar **Tarefa Agendada** (`schtasks /Create /TN "Zeno" /TR "\"<exe>\" --minimized" /SC ONLOGON /RL HIGHEST /F`)
  criada/removida por um comando Rust `set_autostart(enabled)`; `--minimized` inicia direto na bandeja.
- **Instância única**: `tauri-plugin-single-instance`.
- Bundle: NSIS installer, `productName: "Zeno"`, identifier `com.zeno.monitor`.
- Testes: Vitest para utilidades de formatação e para o cliente de protocolo (mock do evento).

## Qualidade
- Nenhum TODO/stub no código entregue; nenhum dado falso exibido como real (se não há dado, mostrar "—" e o motivo).
- Tudo compila sem warnings relevantes: `dotnet build -warnaserror` (exceto avisos de pacotes de terceiros), `tsc --noEmit`, `cargo clippy`.
