# Zeno: compilar, testar, assinar, instalar, atualizar e desinstalar

## Pré-requisitos

- Windows 10/11 x64, Node.js 20+, Rust estável (MSVC), .NET 8 SDK, WebView2 Runtime.
- Para assinar: certificado de assinatura de código (OV ou EV) e `signtool.exe` (Windows SDK). **Não incluído.**

## 1. Testes

```powershell
# Serviço (.NET): unitários + integração que não alteram o Windows
cd service
dotnet build Zeno.sln -warnaserror
dotnet test Zeno.sln

# App (TypeScript/React)
cd ..\app
npm ci
npx tsc --noEmit
npx vitest run

# App (Rust)
cd src-tauri
cargo clippy --all-targets -- -D warnings
cargo test
```

### Testes que exigem administrador

Aparecem como **Ignorado** numa sessão comum (`[AdminFact]` em `Zeno.Service.Tests/TestSupport.cs`):

- `HardeningTests.Leitura_estruturada_do_BCD_como_admin_responde_num_boot_normal`: só **lê** o BCD.
- `HardeningTests.Como_admin_cria_pasta_protegida_e_poe_de_lado_a_pre_criada`: cria pastas numa pasta temporária.

Nenhum dos dois altera o Windows. Para rodar: abra um terminal **como administrador** e execute
`dotnet test service\Zeno.sln --filter "FullyQualifiedName~HardeningTests"`.

### Testes que exigem uma VM (não automatizados)

Não rode na máquina de desenvolvimento: alteram boot, drivers, rede ou reiniciam. Use uma VM com snapshot.

| Cenário | Passos | Resultado esperado |
|---|---|---|
| DDU completo | Baixar o DDU pelo app (como admin) → Remover driver → reiniciar | Modo Seguro → DDU → boot normal; o app mostra o resultado com o código do DDU |
| DDU com falha no safeboot | Antes de reiniciar, renomear o `bcdedit.exe` *na VM*, ou simular a falha pelo log | O script não roda o DDU, mostra a ajuda do `msconfig` e grava `safeboot_failed` |
| DDU cancelado | Agendar e clicar "Cancelar limpeza agendada" | RunOnce, safeboot e política do WU desfeitos |
| Ponto de restauração | Instalar uma versão do driver com Proteção do Sistema ligada e depois desligada | Ligada: "criado" com data. Desligada: falha explicada e pedido de consentimento |
| Reset de rede com IP fixo | Configurar IP fixo e pedir o reset pela correção com IA | Aviso de IP fixo; endereços no Histórico de ações |
| Teste de memória | Agendar e cancelar | `bootsequence` removido |
| Queda no meio | Matar o `zeno-service.exe` durante SFC/DISM | A ação aparece como "interrompida" e não é repetida |
| Privilégios (híbrido) | Instalar; abrir o app sem "como administrador"; fazer uma leitura e uma operação | Sensores completos pelo monitor; cada operação abre UAC e a confirmação "Zeno: confirmar operação de administrador"; "Não" ou UAC negado não altera nada |
| Sem monitor | Apagar `\Zeno\Monitor-<SID>` no Agendador e abrir o app | Aviso "Configuração incompleta"; "Concluir configuração" recria a tarefa com UAC e reconecta |
| Correção com IA | Aprovar uma ação de risco | Auxiliar executa só ela; a correção continua depois sem novo UAC até a próxima ação que altera o sistema |

## 2. Build de release

```powershell
powershell -ExecutionPolicy Bypass -File service\publish.ps1   # testes + publish do serviço para app\src-tauri\binaries
cd app
npm run release                                                 # tauri build + copia para release\Instalar Zeno.exe
```

`npm run release` **não** recompila o serviço: rode o `publish.ps1` antes, sempre.
A versão precisa ser igual em `app/package.json`, `app/src-tauri/tauri.conf.json`, `app/src-tauri/Cargo.toml` e
`service/Zeno.Service/Zeno.Service.csproj`. Suba a versão a cada release; o atualizador compara versões.

## 3. Assinatura de código (depende de certificado; não configurada)

Sem assinatura, o SmartScreen bloqueia o instalador e o atualizador não deve ser ligado.

1. Obtenha um certificado de assinatura de código. EV evita o período de reputação do SmartScreen.
2. Assine **todos** os executáveis, não só o instalador: `zeno.exe`, `zeno-service.exe` e o instalador NSIS.
   No Tauri 2, configure em `app/src-tauri/tauri.conf.json`:
   ```json
   "bundle": { "windows": { "signCommand": "signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /sha1 <IMPRESSAO_DIGITAL> %1" } }
   ```
   `<IMPRESSAO_DIGITAL>` vem do certificado instalado no repositório de certificados ou no token/HSM. Nunca
   versione `.pfx` nem senhas: em CI, use segredos do provedor (por exemplo, Azure Trusted Signing ou secrets do GitHub).
3. O `zeno-service.exe` é gerado pelo `publish.ps1`: assine-o depois do `dotnet publish` e antes do `tauri build`.
4. Verifique: `signtool verify /pa /v "release\Instalar Zeno.exe"`.

## 4. Atualização automática (preparada aqui; depende de chave e servidor)

Hoje **não há** atualizador. Para ligar com segurança (Tauri 2 + `tauri-plugin-updater`):

1. Gere o par de chaves do atualizador: `npx tauri signer generate -w %USERPROFILE%\.tauri\zeno.key`.
   A chave privada e a senha ficam **fora do repositório** (cofre ou secret da CI: `TAURI_SIGNING_PRIVATE_KEY`,
   `TAURI_SIGNING_PRIVATE_KEY_PASSWORD`).
2. Adicione `tauri-plugin-updater` (Cargo e npm), registre o plugin em `lib.rs` e dê a permissão
   `updater:default` só à janela `main`.
3. Em `tauri.conf.json`: `"bundle": { "createUpdaterArtifacts": true }` e
   `"plugins": { "updater": { "pubkey": "<CHAVE PÚBLICA>", "endpoints": ["https://<seu-domínio>/zeno/{{target}}/{{current_version}}"] } }`.
   Use apenas HTTPS em domínio próprio. A assinatura do atualizador é verificada pela chave pública embutida.
4. A interface deve **pedir confirmação** antes de baixar e instalar. O instalador é por máquina, então haverá UAC.
5. Publique `latest.json` com versão, notas e a assinatura gerada no build.

Enquanto os itens 1 a 3 não existirem, não adicione o plugin com chave vazia: o build falha ou fica inseguro.

## 5. Instalação, atualização e desinstalação

| Situação | Comportamento | Dados |
|---|---|---|
| Instalação limpa | NSIS por máquina (`installMode: perMachine`) em `C:\Program Files\Zeno`; UAC. O gancho cria a tarefa do monitor para quem instalou | Cria `%LOCALAPPDATA%\Zeno` na primeira execução |
| Atualização sobre versão anterior | Rodar o instalador novo; ele oferece fechar o Zeno aberto e encerra o monitor. Vindo de uma versão que exigia administrador: a tarefa de início automático `Zeno` (elevada) vira `HKCU\...\Run` e o monitor é criado | `%LOCALAPPDATA%\Zeno` (banco `zeno.db`, `settings.json`, `aikey.bin`, logs, histórico de ações) é **preservado**. Migração de configurações automática (ex.: execução automática da IA revogada com aviso) |
| Desinstalação | Painel "Aplicativos" → Zeno | `%LOCALAPPDATA%\Zeno` e `%ProgramData%\Zeno\secure` **não** são apagados. Pelo template NSIS do Tauri, a opção "apagar dados do app" usa a pasta do identificador (`com.zeno.monitor`), não `Zeno`: confirmar na VM. Remova à mão se quiser |

A desinstalação (gancho `app/src-tauri/windows/hooks.nsh`) remove as tarefas `\Zeno\Monitor-*`, cancela uma
limpeza de DDU **agendada** que ainda não rodou (política do Windows Update, RunOnce, Modo Seguro) e apaga o
início automático da conta de quem desinstala. Não testado em VM ainda.

### Teste de atualização (VM)

1. Instale a versão anterior; use o app (sensores, uma ação desfazível, chave da API salva).
2. Instale a nova por cima.
3. Confira: o histórico de ações continua lá, "Desfazer" funciona, a chave segue salva (`aiKeySet`) e as configurações foram mantidas.
