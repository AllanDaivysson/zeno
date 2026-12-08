# Privilégios: situação atual e proposta

## Situação atual

- `app/src-tauri/windows-app-manifest.xml` usa `requireAdministrator` em release (`build.rs`). O app inteiro
  (Rust, WebView2 com a interface React e o serviço .NET, que herda o token) roda **elevado**.
- Motivos registrados no `build.rs`: sensores de baixo nível (LibreHardwareMonitor/driver), Windows Update Agent,
  PresentMon (ETW). Além disso: BCD, RunOnce em HKLM, pnputil, ponto de restauração, netsh, política do WU.
- A inicialização automática usa uma tarefa agendada com `RunLevel=HighestAvailable` (`autostart.rs`), sem UAC no logon.

**Risco:** a interface é uma página web. Qualquer falha que permita executar script nela (dependência
comprometida, HTML injetado) teria acesso de administrador por meio de `svc_send`. Mitigações atuais: CSP
`script-src 'self'` sem conteúdo remoto, só comandos Tauri próprios nas capabilities, contrato de consentimento
no protocolo (`Protocol/Consent.cs`) e validação de parâmetros no serviço. O contrato **não** protege contra
código rodando dentro da própria interface, porque esse código consegue mandar `confirmed: true`.

## Opções

| Opção | Como funciona | Prós | Contras |
|---|---|---|---|
| A. Manter como está | Tudo elevado | Nenhuma migração | WebView elevado; UAC toda vez que abre manualmente |
| **B. Interface sem elevação + serviço elevado por tarefa agendada (recomendada)** | Manifest `asInvoker`. O serviço roda por uma tarefa agendada `HighestAvailable` criada no instalador, e a interface conversa por named pipe com ACL só para o usuário interativo | Interface sem admin; UAC só na instalação; reaproveita o padrão do autostart | Migração média: troca stdio por pipe, autenticação do cliente, ciclo de vida do serviço |
| C. Serviço do Windows (SCM) como LocalSystem | Serviço instalado; interface sem elevação via pipe | Modelo clássico; sobrevive a logoff | Roda como SYSTEM (mais poder que admin); exige trocar caminhos por usuário (`%LOCALAPPDATA%`, DPAPI de usuário, HKCU) |
| D. Elevação sob demanda | Interface e serviço sem admin; operações privilegiadas abrem um processo auxiliar elevado (UAC) por ação | Menor privilégio contínuo; UAC mostra cada operação | Sensores e PresentMon, que rodam o tempo todo, precisam de admin: ou perdem dados, ou precisam de B ou C para isso |

## Plano recomendado (B), em etapas revisáveis

1. **Pipe autenticado:** o serviço abre `\\.\pipe\zeno-<SID>` com ACL só para o SID do usuário e verifica o
   processo cliente (`GetNamedPipeClientProcessId`, caminho e assinatura do `zeno.exe`). Manter o stdio
   em paralelo durante a transição.
2. **Tarefa do serviço:** o instalador (hook NSIS) cria `\Zeno\Service` com `HighestAvailable`, disparada pelo
   logon e sob demanda pelo app (`schtasks /run`). O app passa a iniciar o serviço por ela, e não como filho.
3. **Manifest da interface:** `asInvoker`. Funções que dependem de admin mostram estado claro se a tarefa não
   existir (instalação antiga), em vez de falhar em silêncio.
4. **Migração:** na primeira execução sem a tarefa, o app oferece "Concluir a instalação" (um UAC) para criá-la;
   dados em `%LOCALAPPDATA%\Zeno` continuam iguais, porque o serviço segue rodando como o mesmo usuário.
5. **Desinstalação:** o hook remove a tarefa e, se houver DDU pendente, desfaz RunOnce, BCD e política do WU.

Impacto para quem usa: nenhuma função removida; um UAC a menos no dia a dia; um UAC na migração.
Nada disso foi implementado: exige testes em VM (instalação limpa, atualização, desinstalação).
