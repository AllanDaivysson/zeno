# Zeno: o que sai do computador

Este documento descreve, a partir do código, quais dados o Zeno envia para fora do PC e o que fica nos logs.
Revise-o sempre que um recurso novo acessar a rede.

## 1. Funções de IA (Anthropic)

A IA **começa desligada**: sem uma chave da API Claude salva em Ajustes, nada é enviado à Anthropic.
Com a chave salva, os dados só saem quando a pessoa clica em **"Explicar com IA"** ou **"Corrigir com IA"** num crash.

| Enviado | Onde no código | Tratamento antes do envio |
|---|---|---|
| Dados do crash: tipo, título, horário, código, módulo, fonte, análise local e texto bruto do evento (até 6.000 caracteres) | `Crashes/AiExplainer.cs` (`BuildPrompt`), `Fix/FixPrompt.cs` (`UserPrompt`) | `AiExplainer.Redact`: caminho do perfil vira `<usuário>`; nome do usuário e do computador são mascarados |
| Hardware: Windows e build, CPU, GPUs com versão do driver, RAM (capacidade, velocidade, fabricante), placa-mãe e BIOS, modelos de disco, plano de energia | idem | Não identifica a pessoa, mas descreve a máquina |
| Temperaturas e uso de CPU/GPU (atuais e máximas perto do crash) | idem | — |
| Na correção: resultado de cada ferramenta que a IA usa (eventos do Windows, lista de crashes, lista de drivers, programas da inicialização, saída de SFC/DISM/CHKDSK etc.) | `Fix/FixService.cs` (resultado das ferramentas) | `Secrets.Redact(AiExplainer.Redact(...))`: perfil, usuário, computador, chaves e tokens mascarados. IPs fixos do reset de rede **não** são enviados (ficam só no histórico local) |
| Respostas da pessoa nas ações manuais (concluído/não deu/pulado + observação até 1.000 caracteres) | `FixService.ManualDone` | Mesma redação: perfil, usuário, computador, chaves e tokens |

**Não** são enviados: a chave da API em texto (vai só no cabeçalho de autenticação para `api.anthropic.com`), documentos, arquivos pessoais, histórico de navegação, senhas.

A chave fica em `%LOCALAPPDATA%\Zeno\aikey.bin`, protegida por DPAPI (escopo do usuário + entropia própria). Qualquer programa rodando na mesma conta do Windows consegue abri-la: é a limitação da DPAPI de usuário.

## 2. Outras conexões

| Destino | Quando | O que vai |
|---|---|---|
| Windows Update (Microsoft) | Procurar/instalar drivers | Inventário de hardware usado pelo próprio Windows Update |
| `www.nvidia.com`, `gfwsl.geforce.com` | Lista de drivers NVIDIA | Modelo da placa (ids públicos de produto) |
| `www.wagnardsoft.com` | Baixar o DDU | Requisição de download comum |
| `speed.cloudflare.com` | Teste de velocidade | Tráfego de teste |
| Servidores DNS públicos (Cloudflare, Google, Quad9…) | Comparar DNS | Consultas DNS de teste |
| Servidores de jogos | Rotas/ping | Pacotes ICMP/traceroute |
| Navegador padrão | Links "abrir site" | Só abre domínios oficiais (`open_url`, lista fixa em `app/src-tauri/src/lib.rs`) |

## 3. Logs

| Arquivo | Conteúdo | Proteções |
|---|---|---|
| `%LOCALAPPDATA%\Zeno\logs\service-AAAAMMDD.log` | Eventos do serviço, erros, consentimentos recebidos | `Log.Write` passa tudo por `Secrets.Redact` (chaves `sk-ant-…`, `Bearer`, `x-api-key`, `api_key`, tokens, senhas) e troca o caminho do perfil por `%USERPROFILE%`. Retenção: 14 dias. Logs antigos são anonimizados no início, sem apagar conteúdo |
| `%LOCALAPPDATA%\Zeno\logs\service-stderr.log` | Saída de erro do serviço, gravada pelo app (Rust) | Caminho do perfil anonimizado na escrita e no arquivo existente |
| `%ProgramData%\Zeno\secure\ddu\ddu-run.log` | Execução do script do DDU no Modo Seguro | Sem dados pessoais além de data/hora e códigos de saída |
| `%LOCALAPPDATA%\Zeno\zeno.db` | Histórico de sensores, crashes, ações (com o estado anterior para desfazer), correções por IA | **Não anonimizado**: pode conter caminhos do perfil e a configuração de rede anterior a um reset. Fica só no PC |

## 4. O que ainda não é garantido

- O texto bruto dos eventos do Windows pode conter nomes de arquivos ou programas da pessoa além do caminho do perfil.
- O modelo de IA definido em `AiExplainer.Model` recebe os dados conforme a política de dados da conta da API da própria pessoa.
