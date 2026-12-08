# Plano 031: Altivy Pocket Relay, sessão remota de agentes pelo app de mensagens

**Data**: 2026-11-30 | **Status**: Aceito (2026-12-07) | **Decisão**: [ADR-006](../../adr/adr-006-sessao-remota-multicanal.md)
**Tarefas**: [tasks.md](tasks.md)

## Objetivo

Ter, em infraestrutura própria, a mesma experiência do **Remote Control** do Claude Code:
o agente trabalha no `servidor-dev` e o desenvolvedor conversa com ele pelo celular, por um
app de mensagens corporativo ou pessoal aprovado. Vale para Claude Code, Copilot e Codex.

| Remote Control (Anthropic) | Relay |
| --- | --- |
| Sessão roda na máquina do desenvolvedor | Sessão roda no `servidor-dev` (ou outro host do usuário) |
| App Claude no celular | Teams, Slack, Telegram ou WhatsApp |
| Tráfego pela infraestrutura da Anthropic | Somente o host do usuário e o canal escolhido |
| Só Claude Code | Claude Code, Copilot (VS Code e CLI), Codex |
| Mandar mensagens, ver a resposta, aprovar ferramentas | Igual, mais perguntas estruturadas, avisos e comandos de sessão |
| Continuar no terminal | `/terminal` no app e `cl -r` no terminal (`--resume <id>`) |

## Arquitetura

```mermaid
flowchart LR
  subgraph Host["servidor-dev"]
    subgraph Agentes["Conectores de agente"]
      CC["claude-code<br/>stream-json + permissões no host"]
      AH["agent-host<br/>AHP (VS Code)"]
      AC["acp<br/>Copilot CLI, outros"]
      CX["codex"]
      HK["hooks<br/>sessões de terminal"]
    end
    CORE["Núcleo<br/>sessões, roteamento, comandos,<br/>aprovações HMAC, identidade, persistência"]
    subgraph Canais["Conectores de canal"]
      TW["teams-workflow"]
      SL["slack (Socket Mode)"]
      TG["telegram (long polling)"]
      WA["whatsapp (webhook)"]
    end
    Agentes <--> CORE <--> Canais
  end
  TW <--> T[Teams]
  SL <--> S[Slack]
  TG <--> G[Telegram]
  WA <-.->|exige ingress| W[WhatsApp]
```

- **Núcleo** (existente, ampliado): o que hoje é `InteractionCoordinator`, `InteractionQueue` e
  `InteractionDispatcher` continua tratando aprovações e perguntas. Ganha sessões,
  conversa, comandos e persistência.
- **Conectores de agente** (`IAgentConnector`) evoluem do `IInteractionSource` atual:
  além de pedidos pendentes, iniciam e retomam sessões, recebem mensagens do usuário e
  emitem eventos da conversa.
- **Conectores de canal** (`IChannelConnector`) evoluem do `WorkflowWebhookClient`:
  enviam eventos ao usuário e entregam ao núcleo as mensagens, cliques e comandos.

## Modelo de conversa

Eventos neutros, nos dois sentidos:

| Evento | Sentido | Exemplos de origem |
| --- | --- | --- |
| `UserMessage` | canal → agente | texto digitado no app |
| `AgentText` | agente → canal | resposta do agente (agregada, não por token) |
| `ToolActivity` | agente → canal | "executando `dotnet test`", resultado resumido |
| `PermissionRequest` | agente → canal → agente | aprovação de ferramenta (botões, HMAC) |
| `Question` | agente → canal → agente | pergunta estruturada (campos tipados) |
| `TurnCompleted` | agente → canal | fim de turno, com custo/tempo quando disponíveis |
| `SessionState` | núcleo → canal | criada, ocupada, aguardando, encerrada, com o terminal |
| `Error` | agente → canal | falha do agente ou do conector |

Cada canal tem limites próprios (tamanho, taxa de envio, edição de mensagens). O núcleo
agrega o texto do agente em blocos e usa a continuação por partes do ADR-005 quando o
conteúdo não cabe.

## Conectores de agente

| Conector | Agente | Protocolo | Conversa livre | Aprovação | Estado |
| --- | --- | --- | --- | --- | --- |
| `claude-code` | Claude Code CLI | `claude -p --input-format stream-json --output-format stream-json --permission-prompts host [--resume <id>]` | sim | sim (host) | a implementar (fase 3) |
| `hooks` | Claude Code no terminal | hooks `PermissionRequest`, `Notification`, `Stop` | não | sim | a implementar (fase 3) |
| `agent-host` | VS Code: Copilot, Claude, Codex | AHP 1.0.0 | a confirmar (envio de turno por cliente adicional) | sim (implementado) | parcial |
| `acp` | Copilot CLI (`copilot --acp`) e outros agentes ACP | Agent Client Protocol (JSON-RPC por stdio) | sim | sim (`session/request_permission`) | a implementar (fase 5) |
| `codex` | Codex CLI | app-server ou ACP (a decidir, D5) | a confirmar | a confirmar | a investigar (fase 6) |

### Claude Code: sessões remotas e de terminal

- **Sessão remota (modo principal):** o Relay inicia o `claude` em modo stream-json na
  pasta do projeto, como processo filho supervisionado. Mensagens do app vão para o
  stdin; a saída vira eventos; os pedidos de permissão chegam ao Relay
  (`--permission-prompts host`) e viram cartões com HMAC. O formato exato das mensagens de
  controle é fixado e testado na fase 3 (contrato da versão 2.1.332).
- **Passagem para o terminal:** `/terminal` no app encerra o processo do Relay sem perder
  a conversa e responde com o comando `cl -d <pasta> -r <id>`.
- **Passagem para o celular:** com a sessão de terminal encerrada, `/retomar <id>` no app
  reabre a conversa como sessão remota (`--resume <id>`). Enquanto o terminal estiver com
  a sessão, o Relay só acompanha pelos hooks.
- **Sessões em segundo plano** (`claude --bg`, `attach`), decisão D6 (2026-12-01): o Relay
  **não** conduz uma sessão `--bg`. O CLI 2.1.332 só recebe mensagens de uma sessão `--bg`
  pelo `claude attach` (interface do terminal), sem canal programático; por isso continua
  valendo um dono por vez (`/terminal` e `/retomar`). Sessões `--bg` e de terminal entram no
  Relay pelos **hooks** (S3-07): `claude agents --json` lista as sessões (id, pasta,
  `status`/`state`, por exemplo `waiting blocked`); os hooks `Notification`, `Stop` e
  `PermissionRequest` disparam também em segundo plano, e o `PermissionRequest` decide o
  pedido (`allow`/`deny`). Assim o celular recebe avisos e aprova ferramentas dessas sessões,
  mas a conversa livre continua exigindo `/retomar`.

## Conectores de canal

| Canal | Recebe texto livre | Botões / campos | Transporte | Ingress | Observação |
| --- | --- | --- | --- | --- | --- |
| `teams-workflow` | sim, por **cartão de composição** (campo de texto + Enviar) | sim (Adaptive Card) | HTTPS de saída + `202`/`Location` | não | já em produção na homologação; sem bot |
| `teams-bot` | sim | sim | Bot Framework | sim (ou relay da Azure) | opcional, se a organização aprovar |
| `slack` | sim | sim (Block Kit) | Socket Mode (WebSocket de saída) | não | exige app no workspace |
| `telegram` | sim | sim (inline keyboard) | Bot API, long polling | não | dados passam pelo Telegram |
| `whatsapp` | sim | limitado (botões de resposta, listas) | Cloud API | **sim** (webhook HTTPS) | janela de 24 h e templates; depende de gateway aprovado |

### Teams sem bot: cartão de composição

O Workflow só devolve respostas de cartões, não mensagens soltas do chat. Para conversar
mesmo assim, cada sessão remota mantém um **cartão de composição** aguardando resposta:
um campo de texto, o botão **Enviar** e atalhos (**Parar**, **Status**, **Terminal**).
Ao enviar, o texto vira `UserMessage` e o Relay publica um novo cartão de composição.
Saídas do agente chegam pelo ramo informativo (`relay.kind = info`). Limite conhecido:
o usuário não inicia uma conversa do zero pelo chat; usa o cartão **Nova sessão**, que o
Relay mantém publicado.

## Comandos

Iguais em todos os canais (texto começando com `/` ou botões equivalentes):

| Comando | Efeito |
| --- | --- |
| `/nova <pasta> [agente]` | Cria sessão remota (agente padrão configurável) |
| `/sessoes` | Lista sessões: id curto, agente, pasta, estado, dono (Relay ou terminal) |
| `/usar <id>` | Escolhe a sessão ativa desta conversa |
| `/status` | Estado da sessão ativa e última atividade |
| `/parar` | Interrompe o turno em andamento |
| `/terminal` | Passa a sessão para o terminal e mostra o comando `cl` |
| `/retomar <id>` | Traz uma sessão de volta para o Relay |
| `/encerrar` | Encerra a sessão remota |

## Configuração

```json
{
  "Relay": {
    "DryRun": false,
    "Agents": [
      { "Name": "claude", "Type": "claude-code", "Enabled": true, "DefaultFolder": "~/projetos" },
      { "Name": "vscode", "Type": "agent-host", "Enabled": true },
      { "Name": "claude-terminal", "Type": "hooks", "Enabled": true, "AwayMode": "tmux-detached" },
      { "Name": "copilot", "Type": "acp", "Enabled": false, "Command": "copilot --acp" }
    ],
    "Channels": [
      { "Name": "teams", "Type": "teams-workflow", "Enabled": true },
      { "Name": "telegram", "Type": "telegram", "Enabled": false }
    ],
    "Identity": { "PairingRequired": true }
  }
}
```

`Relay:Sources` (fase 1) passa a se chamar `Relay:Agents`, com leitura compatível do nome
antigo durante a transição. Secrets de cada canal (URL do Workflow, tokens de bot)
continuam em arquivos `0600`.

## Fases

| Fase | Entrega | Critério de saída |
| --- | --- | --- |
| 0, 1 | ✅ Prova com Teams, núcleo com fontes, fila, cartão completo (plano 030) | Concluídas |
| **2. Sessões e canais** | `IAgentConnector`, `IChannelConnector`, modelo de conversa, registro de sessões, roteamento e comandos, persistência, identidade e pareamento; Teams refeito como conector de canal (cartão de composição e ramo `info`) | Testes de contrato do núcleo; o fluxo atual de aprovação continua igual |
| **3. Claude Code remoto (MVP)** | Conector `claude-code` (stream-json + host de permissões), passagem para o terminal e de volta; conector `hooks` para sessões de terminal (avisos e aprovações) | R-1 a R-8 com Teams no `servidor-dev` |
| **4. Mais canais** | `telegram` e `slack`; `whatsapp` depois de um gateway aprovado (D4) | R-1 a R-6 em cada canal |
| **5. Copilot** | `agent-host`: envio de mensagem ao chat (se o AHP permitir) e prova SC-009 da spec 029; `acp` com `copilot --acp` | R-1 a R-6 com Copilot |
| **6. Codex** | Conector `codex` (D5) | R-1 a R-6 com Codex |
| **7. Operação e produto** | Serviço de usuário (Quadlet), runbook, métricas, multiusuário, empacotamento e licença | Homologação e aceite do ADR-006 |

O MVP é a fase 3: Claude Code pelo Teams, no `servidor-dev`.

## Critérios de aceite (MVP, fase 3)

- **R-1**: `/nova ~/projetos/<pasta>` no Teams cria uma sessão Claude Code no `servidor-dev` e
  responde com o id curto.
- **R-2**: uma mensagem enviada pelo cartão de composição chega ao agente e a resposta
  aparece no Teams, dividida em partes quando necessário.
- **R-3**: um pedido de permissão vira cartão com o comando completo; **Aprovar** executa
  uma vez, **Recusar** não executa, e uma segunda resposta ao mesmo cartão é `duplicate`.
- **R-4**: com a máquina local desligada, a sessão continua e os avisos de fim de turno
  chegam ao Teams.
- **R-5**: `/terminal` encerra o processo do Relay e devolve o comando `cl`; no terminal, a
  conversa continua com o histórico.
- **R-6**: depois de sair do terminal, `/retomar <id>` traz a sessão de volta ao Relay com
  o histórico.
- **R-7**: mensagens e cliques de quem não está na lista do canal são ignorados e
  registrados; nada é executado.
- **R-8**: reinício do serviço do Relay recupera as sessões e os vínculos conversa↔sessão
  sem repetir ações.

## Decisões tomadas

- **D1** (2026-11-30): o produto se chama **Altivy Pocket Relay**. Repositório
  `altivy-it/PocketRelay`; solução e projetos `Altivy.PocketRelay.*` (Domain, Application,
  Channels.Teams, Agents.AgentHost, Host, Persistence.Sqlite); a configuração mantém
  `Relay:*` e `RELAY_*`.
- **D2** (2026-11-30): persistência em SQLite (`Microsoft.Data.Sqlite`), arquivo `0600`.
- **D3** (2026-11-30): somente Teams por enquanto; demais canais ficam planejados.
- **D6** (2026-12-01): sessões `--bg` do Claude Code não são conduzidas pelo Relay (sem
  canal programático de entrada além do `claude attach`); avisos e aprovações dessas
  sessões e das de terminal vêm pelos hooks (S3-07), e a conversa livre pelo Teams exige
  `/retomar`. Evidência: sessões `--bg` reais no `servidor-dev`, com `agents --json` e os hooks
  `Notification`, `Stop` e `PermissionRequest` (este com recusa devolvida pelo hook).

## Decisões abertas

| ID | Decisão | Recomendação |
| --- | --- | --- |
| D4 | Ingress para WhatsApp | Gateway HTTPS aprovado (proxy reverso ou túnel corporativo) ou deixar o WhatsApp fora |
| D5 | Protocolo do Codex | Avaliar app-server e ACP na versão a fixar |
| D7 | Agente padrão de `/nova` | `claude` (Claude Code) |

## Riscos

- O formato stream-json e o protocolo de permissões do Claude Code podem mudar; versão
  fixada pelo Ansible, testes de contrato com mensagens gravadas da versão 2.1.332.
- O Workflow do Teams não recebe mensagens soltas; o cartão de composição resolve o
  essencial, mas não é igual a um chat. Se for limitante, o `teams-bot` exige ingress.
- Cada canal novo passa o conteúdo completo por um terceiro; decisão de uso por canal (D3).
- Um único host e um único usuário no MVP; multiusuário fica para a fase 7.
