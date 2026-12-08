# Zeno v2: novas funcionalidades (complementa SPEC.md)

Mesmas regras do SPEC.md: protocolo JSON Lines, camelCase, textos em pt-BR, sem dados falsos, cada handler com try/catch,
tarefas longas assíncronas com eventos de progresso, nada destrutivo sem chamada explícita do app.
**Toda ação que altera o sistema grava antes o estado anterior** (para desfazer) em `%LOCALAPPDATA%\Zeno\undo\` e
registra no log de ações (`actions` no SQLite: id, time, origin "user"|"ai", action, params, result, undoable).

## 1. Drivers de vídeo: remover e escolher a versão

### Versões disponíveis: `gpu.versions` → `{ gpu: {name, vendor, installedVersion}, versions: GpuDriverVersion[] }`
```ts
GpuDriverVersion = {
  id: string, version: string,            // versão "do fabricante" quando possível (ex. Adrenalin 25.11.1 / NVIDIA 581.57) + versão WDDM
  wddmVersion: string|null, releaseDate: string|null,
  source: "local" | "vendor",
  installable: boolean,                    // true = Zeno instala sozinho; false = abre a página oficial
  url: string|null,                        // página oficial de notas/download
  notes: string                            // pt-BR (ex. "Versão já instalada antes neste PC", "Recomendada para RX 5000")
}
```
- **local**: pacotes de driver de vídeo que estão no DriverStore (`pnputil /enum-drivers /class Display`, cultura invariável;
  parse robusto da saída, que é localizada: use `/format xml` se a versão do Windows suportar, verifique). Instalação de uma versão local:
  `pnputil /add-driver <inf> /install` + atualizar o dispositivo para essa versão (verifique o método correto: `pnputil /add-driver` sozinho
  não força downgrade; use `UpdateDriverForPlugAndPlayDevicesW` com `INSTALLFLAG_FORCE` via P/Invoke newdev.dll).
- **vendor**: NVIDIA: lista de versões pela API pública que o site da NVIDIA usa (pesquise e verifique o endpoint real; se não houver
  endpoint estável, use a página oficial), com download e instalação silenciosa (`setup.exe -s -noreboot` ou o equivalente atual, verifique),
  `installable: true`. AMD: a AMD bloqueia download automático (exige referer/aceite), então liste as versões recentes do Adrenalin a
  partir de uma fonte oficial verificável (página de release notes da AMD); `installable:false`, `url` da página da versão.
  Intel: link para a página oficial. Se a fonte online falhar, retornar só as locais + campo `vendorError` em pt-BR.
- `gpu.installVersion` `{ id, createRestorePoint }` → progresso em `drivers.progress`; resultado `{ ok, rebootRequired, message }`.

### Remoção limpa com DDU: `gpu.ddu.status`, `gpu.ddu.prepare`, `gpu.ddu.run`
- `gpu.ddu.status` → `{ downloaded: bool, version: string|null, path: string|null }`.
- `gpu.ddu.prepare` → baixa a versão mais recente do **site oficial** Wagnardsoft (verifique a URL/página real e a forma de descobrir a
  última versão; confira a assinatura Authenticode do exe/7z antes de usar; extraia em `%LOCALAPPDATA%\Zeno\tools\DDU\`). Eventos de progresso.
  Não redistribuir o DDU no instalador.
- `gpu.ddu.run` `{ vendor: "amd"|"nvidia"|"intel", afterwards: "none"|"installLatest"|"installVersion", versionId?: string, createRestorePoint: bool }`:
  1) ponto de restauração; 2) desativar o Windows Update de drivers temporariamente (`ExcludeWUDriversInQualityUpdate`, guardar valor anterior);
  3) gravar um script de pós-boot; 4) `bcdedit /set {current} safeboot minimal`; 5) chave `RunOnce` com prefixo `*` (roda em Modo Seguro)
  que executa o script: **primeiro `bcdedit /deletevalue {current} safeboot`** (para nunca ficar preso em Modo Seguro), depois o DDU com as
  flags de linha de comando reais da versão baixada (verifique na documentação/`-help`: ex. `-silent -clean<Vendor> -restart`);
  6) reiniciar só depois que o app confirmar (`restartNow: true` na chamada ou o app chama `system.restart`).
  Após voltar ao Windows normal, na próxima inicialização o serviço detecta o marcador, restaura a política de drivers do Windows Update
  (se `afterwards` instalar driver, faz isso antes de restaurar) e emite `gpu.ddu.done` `{ ok, message }`.
  Testes unitários para a geração do script (ordem dos comandos, aspas em caminhos com espaço).
- `system.restart` `{ delaySec }` → `shutdown /r /t <n>`.

## 2. Correção automática por IA (aba Crashes)

- Métodos: `fix.start { crashId }` → `{ runId }`; `fix.approve { runId, actionId, approved: bool }`;
  `fix.manualDone { runId, actionId, result: "done"|"cant"|"skipped", note?: string }`; `fix.cancel { runId }`; `fix.get { runId }` → `FixRun`;
  `fix.list { crashId? }` → `FixRun[]` (histórico).
- Eventos: `fix.update` → `FixRun` completo (a cada mudança).
```ts
FixRun = { runId, crashId, status: "running"|"waiting_approval"|"waiting_manual"|"done"|"failed"|"cancelled",
  startedAt, endedAt|null, summary: string|null /* markdown final pt-BR */,
  steps: FixStep[] }
FixStep = { actionId, time, kind: "thought"|"action"|"manual"|"result",
  tool?: string, title: string /* pt-BR curto */, detail?: string, risk?: "safe"|"risky",
  state: "pending_approval"|"running"|"ok"|"failed"|"rejected"|"waiting_user"|"done"|"cant"|"skipped",
  output?: string /* truncado a 4 KB */ }
```
- **Implementação**: SDK oficial `Anthropic` (C#), modelo `claude-opus-5-5`, **loop manual de tool use** (precisamos de aprovação humana
  entre as chamadas). Antes de escrever, leia no skill: `csharp/claude-api/README.md` e `csharp/claude-api/tool-use.md` e
  `shared/tool-use-concepts.md` em `C:\Users\AllanD\AppData\Local\Temp\claude\bundled-skills\2.1.337\b17dc84bca9d513b3d88dd2a2f006be8\claude-api\`.
  Atenção: `tool_choice` forçado (`any`/`tool`) dá 400 neste modelo; use `auto`. Ferramentas com `strict: true`. Trate `refusal`.
  Limite de 30 chamadas de ferramenta por execução e timeout geral de 60 min. Reenvie o `content` completo da resposta do assistente
  a cada volta (blocos de thinking inclusive, sem editar o histórico).
- **A IA nunca tem shell livre.** Só ferramentas desta lista fechada, executadas pelo serviço:
  - Seguras (rodam sozinhas): `get_system_info`, `get_crash_details`, `get_recent_crashes`, `get_sensor_history`, `read_event_log`
    (filtros limitados: log System/Application, ids, janela de tempo, máx 50 eventos), `get_disk_health`, `get_driver_list`,
    `run_sfc` (`sfc /scannow`, saída em UTF-16, pode levar ~15 min), `run_dism_restorehealth`, `run_chkdsk_scan` (`chkdsk C: /scan`, online),
    `clear_temp_files`, `set_power_plan` (balanced/high/ultimate), `get_memory_test_results`.
  - Arriscadas (precisam de aprovação no app): `rollback_gpu_driver` / `install_gpu_driver_version`, `remove_gpu_driver_ddu`,
    `schedule_memory_test` (mdsched → reinício), `schedule_chkdsk_repair` (`chkdsk C: /f` no próximo boot), `disable_startup_item`,
    `reset_network_stack` (winsock/ip reset), `restart_computer`, `undo_action` (desfaz algo registrado).
  - `request_manual_action { title, steps: string[], reason, safety: string }`: pausa e mostra um checklist ao usuário
    (ex. "Remova um pente de RAM e teste", "Reencaixe a placa de vídeo no slot PCIe", "Limpe a poeira do cooler", "Atualize a BIOS
    pelo site da ASUS"). O resultado (`done`/`cant`/`skipped` + nota) volta como tool_result.
  - `finish { summary_markdown, fixed: bool, next_steps: string[] }`.
- Ponto de restauração antes da primeira ação que altera o sistema. Ações que exigem reinício: a execução fica em estado salvo no SQLite e,
  depois do boot, continua automaticamente quando o app abre (emitir `fix.update`) com o resultado (ex. o resultado do teste de memória).
- System prompt pt-BR: técnico de PC cuidadoso, diagnóstico antes de agir, ação mais simples e reversível primeiro, explica cada passo em
  uma linha para leigo, sempre pede ação manual quando a causa provável é hardware, nunca promete o que não pode verificar.
- Dados enviados à IA: mesmos mascaramentos de AiExplainer (usuário/nome do PC).
- Erros `ai_not_configured` / `ai_invalid_key` etc. iguais aos do explainAi.

## 3. Saúde do SSD/RAM
- `health.disks` → `DiskHealth[]`: modelo, tipo, `healthStatus` (Healthy/Warning/Unhealthy), temperatura, `wearPct` (desgaste),
  `powerOnHours`, `readErrors`, `writeErrors`, `mediaErrors`, `unsafeShutdowns`, `availableSparePct` (NVMe), fonte dos dados.
  Fonte: `MSFT_StorageReliabilityCounter` / `MSFT_PhysicalDisk` (root\Microsoft\Windows\Storage) e/ou LibreHardwareMonitor (NVMe SMART).
  Campos que não vierem = null. `assessment: string` pt-BR (ex. "Desgaste 3%, sem erros de mídia: saudável").
  Relacionar com crashes 0x154/0x7A/0xF4 (o KnowledgeBase passa a citar a saúde do disco quando disponível).
- `health.memtest.schedule` → agenda o Diagnóstico de Memória do Windows no próximo boot (`mdsched` não tem CLI silenciosa:
  verifique o método correto, ex. `bcdedit /bootsequence {memdiag}`), e `restartNow` opcional.
- `health.memtest.results` → lê `Microsoft-Windows-MemoryDiagnostics-Results` (ids 1101/1102/1201/1202) → `{ lastRun, passed: bool, message }`.

## 4. Modo Jogo (um clique, reversível)
- `gamemode.status` → `{ active: bool, items: GameModeItem[] }`; `gamemode.apply { items: string[] }`; `gamemode.revert`.
- Itens (cada um com estado atual, se precisa de reinício e se é suportado na máquina):
  `ultimatePowerPlan` (duplicar o esquema e9a42b02-d5df-448d-aa00-03f14749eb61 se não existir; guardar o plano anterior),
  `windowsGameMode` (`HKCU\Software\Microsoft\GameBar\AutoGameModeEnabled`), `hags` (`HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode`=2, reinício,
  só se a GPU/driver suportar), `closeBackgroundApps` (lista de processos pesados conhecidos em execução, ex. navegadores, OneDrive, launchers não usados:
  **o app mostra a lista e o usuário marca quais fechar**, nunca fechar processos do sistema), `clearShaderCache` (DirectX `D3DSCache` + cache do
  fabricante, ex. `%LOCALAPPDATA%\AMD\DxCache`, `DxcCache`, `GLCache`; NVIDIA `DXCache`/`GLCache`; pular arquivos em uso), `disableXboxGameBarCapture`
  (`GameDVR_Enabled`/`AppCaptureEnabled`).
- `revert` restaura exatamente os valores salvos (exceto cache limpo e apps fechados, que não têm desfazer: avisar).

## 5. Programas na inicialização
- `startup.list` → `StartupItem[]`: `{ id, name, publisher, command, location: "HKCU Run"|"HKLM Run"|"HKLM Run (32-bit)"|"Pasta Inicializar"|"Pasta Inicializar (todos)"|"Tarefa agendada",
  enabled, impact: "alto"|"médio"|"baixo"|null, impactSource: string|null, signed: bool|null }`.
  Ativar/desativar com as chaves `StartupApproved` (mesmo mecanismo do Gerenciador de Tarefas; bytes 0x02 = ativado, 0x03 = desativado).
  Impacto: só se der para medir de verdade (ex. eventos `Microsoft-Windows-Diagnostics-Performance/Operational` 101–110 de atraso no boot); senão null.
- `startup.setEnabled { id, enabled }`. Nunca apagar entradas. Não listar/alterar o próprio Zeno sem avisar.

## 6. Rede para jogos
- `net.ping { targets?: string[] }` → mede latência, jitter (desvio médio entre amostras) e perda (20 amostras) para uma lista de alvos
  com nome amigável: servidores reais e estáveis, verificados por você (ex. gateway local, 1.1.1.1, 8.8.8.8 e endpoints regionais
  públicos de nuvens usados por jogos, como `dynamodb.sa-east-1.amazonaws.com` São Paulo; use conexão TCP 443 quando ICMP for bloqueado
  e diga qual método foi usado). Progresso em eventos `net.progress`.
- `net.dns.benchmark` → tempo médio de resolução (10 domínios comuns, sem cache, consulta UDP direta ao servidor) para: DNS atual,
  Cloudflare (1.1.1.1/1.0.0.1), Google (8.8.8.8/8.8.4.4), Quad9 (9.9.9.9/149.112.112.112).
- `net.dns.set { provider: "cloudflare"|"google"|"quad9"|"auto" }` no adaptador ativo (o da rota padrão), IPv4 e IPv6, guardando o anterior;
  `auto` = volta ao DHCP / valor salvo. Depois limpa o cache DNS.

## App: telas
- **Drivers**: card "Placa de vídeo" no topo com: versão atual, botão "Trocar versão" (modal com lista: locais e do fabricante, data,
  selos "Já usada neste PC"/"Mais recente"/"Abre site oficial", instalar com ponto de restauração) e botão "Remover driver (limpeza completa)" →
  assistente em passos: explicação do que vai acontecer (Modo Seguro, reinício, tempo estimado), baixar DDU (progresso), escolher o que
  fazer depois (nada / instalar a mais recente / instalar uma versão), confirmação final forte ("O PC vai reiniciar"), reiniciar.
  Ao voltar, notificação com o resultado (`gpu.ddu.done`).
- **Crashes**: no detalhe, botão "Corrigir com IA" (só com chave configurada). Painel de execução com linha do tempo dos passos:
  ícones por tipo, ações seguras rodando, ações arriscadas com botões "Permitir"/"Recusar" e explicação do risco, ações manuais como
  checklist destacado (ícone de ferramenta, passos numerados, aviso de segurança tipo "Desligue o PC da tomada antes de abrir") com
  botões "Fiz isso", "Não consigo", "Pular" + campo de observação; botão "Parar". Ao final, resumo em markdown. Histórico de execuções.
  Toggle nas Ajustes: "Permitir que a IA execute ações seguras sozinha" (padrão ligado); se desligado, todas as ações pedem aprovação.
  Aviso de custo: usa a sua chave da API Claude.
- **Nova aba "Otimizar"** (entre Jogos e Crashes): seções Modo Jogo (toggle geral + itens com status, "precisa reiniciar", lista de apps
  para fechar com checkboxes), Saúde (cards por disco com desgaste/erros + avaliação; teste de memória: agendar/últimos resultados),
  Inicialização (tabela com toggle, local, editor/assinatura, impacto), Rede (teste de ping com tabela latência/jitter/perda; DNS: benchmark,
  provedor atual, botão para trocar e para voltar ao automático).
- **Ajustes**: seção "Histórico de ações" (log de `actions` com origem usuário/IA e botão "Desfazer" quando possível) → métodos
  `actions.list` e `actions.undo { id }`.
