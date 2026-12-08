# Privilégios: arquitetura híbrida

## Resumo

| Processo | Privilégio | Como inicia | O que pode fazer |
|---|---|---|---|
| Interface (`zeno.exe`, WebView2 + Rust) | **Sem administrador** (manifesto `asInvoker`) | Pela pessoa, ou por `HKCU\...\Run` com `--minimized` | Mostrar dados; pedir operações |
| Monitor (`zeno-service.exe --mode monitor --pipe`) | Administrador, sem UAC | Tarefa agendada `\Zeno\Monitor-<SID>` (`HighestAvailable`, no logon do usuário e sob demanda) | **Só leitura**: sensores, FPS (PresentMon/ETW), varreduras, diagnósticos, histórico, configurações do app, IA sem executar ações |
| Auxiliar (`zeno-service.exe --mode op`) | Administrador, **com UAC a cada operação** | Pela interface, via `ShellExecuteExW("runas")` | **Uma** operação que altera o Windows, depois de uma confirmação nativa |

A lista de operações que alteram o Windows fica em `service/Zeno.Service/Protocol/MethodPolicy.cs`
(`MethodPolicy.Privileged`) e é espelhada em `app/src-tauri/src/privilege.rs` (`PRIVILEGED_METHODS`);
`PrivilegeTests.Lista_privilegiada_do_Rust_bate_com_a_do_servico` falha se as duas divergirem.

## Por que não "interface comum + serviço elevado por pipe" (opção B anterior)

A proposta anterior colocava todo o serviço elevado atrás de um pipe com ACL do usuário. Qualquer programa
rodando na mesma conta, sem admin, consegue abrir esse pipe (ou injetar código no `zeno.exe`, que roda com o
mesmo token) e mandar `drivers.install`, `gpu.ddu.run` ou `actions.undo` com `confirmed: true`. Isso
transformaria o Zeno numa forma de virar administrador sem UAC. Por isso o pipe contínuo só serve leitura.

## Fluxos

**Leitura.** A interface (`sidecar.rs`) abre `\\.\pipe\Zeno.Monitor.<SID>`. Se ele não existir, roda
`schtasks /Run /TN \Zeno\Monitor-<SID>` e espera até 15 s. Antes de usar, confere que o servidor do pipe
(`GetNamedPipeServerProcessId`) é o `zeno-service.exe` da pasta do app. O monitor, por sua vez, só aceita como
cliente o `zeno.exe` da pasta dele (`PipeHost.IsTrustedUi`), cria o pipe com `FirstPipeInstance` e DACL só
para o usuário, SYSTEM e Administradores.

**Operação.** `svc_send` vê que o método é privilegiado e chama `privilege::run_operation`:

1. A linha JSON vai em base64url na linha de comando: `--mode op --request <b64> --out-pipe Zeno.Op.<128 bits
   aleatórios> --client-pid <pid da interface>`. A linha de comando de um processo elevado não pode ser alterada
   depois que ele inicia.
2. UAC. Se a pessoa negar, a interface recebe `consent_denied` e nada acontece.
3. O auxiliar confere que é administrador, valida a requisição (`OperationMode.ParseArgs`: só métodos
   privilegiados, tamanho máximo), cria o pipe de saída e só segue se quem conectar for o PID informado.
   A interface confere que o servidor do pipe é o processo que ela abriu.
4. **Confirmação nativa** (`OperationPrompt`): uma `MessageBox` do processo elevado, com "Não" como padrão,
   descreve a operação a partir dos parâmetros que serão executados (e, para `fix.approve`, do título e risco
   gravados no histórico, não de texto enviado pela interface). Processos comuns não conseguem clicar nela (UIPI).
   **Essa janela é a barreira de segurança**: o UAC sozinho mostraria só "zeno-service.exe".
5. O auxiliar executa a operação pelo mesmo `Router` (contrato de consentimento e validações continuam valendo),
   repassa eventos de progresso e a resposta com o id original, e encerra.

**Correção com IA.** O monitor conduz a conversa com a IA, mas nunca executa uma ferramenta que altere o
sistema, nem em modo automático: a ação fica aguardando aprovação. Aprovar abre o auxiliar, que executa
**só aquela ação** (com o ponto de restauração antes, se exigido) e não chama a IA; em seguida a interface
manda `fix.resume` ao monitor. Recusar usa `fix.reject`, sem UAC. Por isso a opção "ações seguras sem pedir"
passa, na prática, a pedir confirmação para tudo que altera o Windows.

**Sem o monitor** (instalação antiga, tarefa apagada, pasta fora de Arquivos de Programas): a interface sobe um
filho sem elevação em `--mode monitor` por stdio. Temperaturas e outros sensores que exigem administrador
ficam indisponíveis e a interface mostra "Configuração incompleta" com o botão **Concluir configuração**
(`app.installMonitor`, pelo auxiliar).

**Interface aberta como administrador** (pessoa usou "Executar como administrador", ou a tarefa antiga
`Zeno` ainda existe): modo `full`, igual às versões anteriores (filho stdio com todos os métodos).

## Instalação, atualização e desinstalação (`app/src-tauri/windows/hooks.nsh`)

- Antes de instalar/atualizar: encerra `zeno-service.exe` (o monitor mantém o arquivo aberto).
- Depois de instalar: `zeno-service.exe --install-task` cria `\Zeno\Monitor-<SID>` para quem instalou
  (SDDL: usuário só lê e executa; só SYSTEM e Administradores alteram) e migra a tarefa antiga `Zeno`
  (interface elevada no logon) para `HKCU\...\Run`.
- Antes de desinstalar: `--uninstall-task` remove todas as tarefas `\Zeno\Monitor-*` e cancela uma limpeza
  DDU agendada que ainda não rodou (Modo Seguro, RunOnce, política do Windows Update); apaga o `Run`.
- A tarefa só é criada se o serviço estiver em Arquivos de Programas (`MonitorTask.IsProtectedInstallDir`):
  uma pasta gravável por usuário comum não pode iniciar nada como administrador.

## Riscos que continuam

- **Estado gravável pelo usuário lido por código elevado (corrigido).** `%LOCALAPPDATA%\Zeno` é da conta do
  usuário. O que o código elevado usa de lá é assinado com HMAC-SHA256 (`Util/Integrity.cs`) por uma chave em
  `%ProgramData%\Zeno\secure\keys\integrity.key`, legível só por SYSTEM e Administradores:
  - estado para desfazer (`actions.undo`, coluna `sig`: id, ação, título e dados);
  - estado anterior do Modo Jogo (`gamemode.revert`);
  - ações pendentes da correção com IA (execução, ferramenta, parâmetros e risco calculado).

  Registro alterado, inserido por fora ou sem assinatura é recusado (`integrity_failed`) antes de qualquer
  alteração, e a confirmação nativa avisa que será recusado. O título, o risco e os parâmetros mostrados na
  confirmação de uma ação da IA vêm do registro assinado e do catálogo, não do passo exibido na tela.
  Na atualização, o primeiro processo elevado assina **uma vez** os registros de desfazer e o estado do Modo
  Jogo que já existiam (marca na pasta protegida); um registro adulterado **antes** dessa primeira execução
  seria aceito. Correções com IA que estavam aguardando aprovação durante a atualização não são migradas: a
  ação é recusada e é preciso iniciar outra. No modo limitado (sem o monitor) a correção com IA roda sem
  elevação e sem chave: as ações que ela pede não podem ser aprovadas até concluir a configuração. Ainda não assinados (impacto menor): a marca "já desfeito" (permite desfazer de novo
  um registro legítimo) e o caminho do executável de um jogo (o monitor só extrai ícone e nome do produto dele).
- **Interface comprometida pode pedir operações.** Ela continua conseguindo abrir o auxiliar; a proteção é o
  UAC mais a confirmação nativa, que a pessoa precisa ler.
- **Conta padrão com credenciais de administrador** (UAC pedindo usuário e senha de outra conta): o auxiliar e o
  instalador rodariam como **outra** conta, com outro `%LOCALAPPDATA%`, outra DPAPI e outro SID. Não é
  suportado hoje; a suposição é uma conta administradora com UAC de aprovação.
- **Monitor fica rodando** depois de fechar a interface (como o serviço antigo na bandeja). Ele não aceita
  operações, mas lê sensores e grava histórico.
- **Duas instâncias da correção com IA** (monitor e auxiliar) compartilham o estado pelo banco; o bloqueio por
  execução é por processo. O fluxo evita sobreposição (o monitor só retoma depois do auxiliar terminar), mas
  não há trava entre processos.

## O que foi testado e o que falta

Automatizado, sem UAC nem tarefa real (`PrivilegeTests`, `privilege.rs`, `fix.test.ts`): monitor recusa
todo método privilegiado; auxiliar recusa os demais, requisições malformadas, PID e nome de pipe inválidos;
XML e SDDL da tarefa; filtro da desinstalação; regra de cliente confiável; texto da confirmação; listas
espelhadas iguais; codificação base64url e argumentos do auxiliar. Fumaça real com o executável: monitor por
stdio respondeu `privileged_required` a `net.dns.set` e `system.restart`; auxiliar sem elevação saiu com
código 3 sem executar.

**Exige VM com Windows (não executado):** instalação limpa e atualização a partir da versão elevada (tarefa
antiga migrada, monitor criado e conectado), UAC negado e aceito, "Não" na confirmação nativa, cada operação
privilegiada de ponta a ponta, correção com IA aprovando pelo auxiliar e retomando no monitor, "Concluir
configuração", desinstalação com DDU agendado, e uma conta padrão.
