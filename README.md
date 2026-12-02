# Altivy Pocket Relay

**O "Remote Control" dos seus agentes de IA, na sua infraestrutura e no seu app de
mensagens.** O Pocket Relay roda no seu servidor de desenvolvimento e liga agentes como o
Claude Code, o Copilot CLI e o Agent Host do VS Code ao Microsoft Teams. Pelo celular você abre
uma sessão numa pasta do servidor, conversa com o agente, aprova ou recusa cada ferramenta e,
quando quiser, passa a mesma conversa para o terminal e depois a traz de volta. O tráfego
não passa pela infraestrutura do fornecedor do agente: o Relay só faz conexões de saída
para o canal de mensagens e para a API do próprio agente.

> Na configuração (`Relay:*`, `RELAY_*`) o nome curto é **Relay**. Licença [MIT](LICENSE).

## O que ele faz

| Recurso | Situação |
| --- | --- |
| **Sessões remotas do Claude Code**: `/nova <pasta>`, conversa livre, resposta completa no canal | Pronto e homologado |
| **Aprovação de ferramentas**: cartão com o comando ou o arquivo completo, Aprovar/Recusar, recusa automática sem resposta no prazo | Pronto |
| **Passagem para o terminal e volta**: `/terminal` devolve `cl -d <pasta> -r <id>`; `/retomar` traz a conversa de volta com o histórico | Pronto |
| **Sessão continua com sua máquina desligada**; reinício do Relay retoma sessões e o cartão aberto | Pronto |
| **Agent Host do VS Code** (AHP): perguntas e aprovações de um chat existente do VS Code | Pronto |
| **Sessões abertas no terminal** (`cl`, `claude --bg`): com `/ausente`, avisos e aprovações chegam ao canal pelos hooks do Claude Code | Pronto e homologado |
| **Sessões remotas do Copilot CLI** (`copilot --acp`): `/nova <pasta> copilot`, conversa, aprovações, `/terminal` | Pronto e homologado |
| Codex | Planejado |

| Canal | Situação |
| --- | --- |
| [Microsoft Teams](docs/canais/teams.md) (Teams Workflow) | Pronto |
| Slack, Telegram, WhatsApp | Planejados; cada um terá o seu documento em [docs/canais](docs/canais/) |

## Como funciona

```text
 Celular / canal                    Servidor (Relay)                             Agente
┌───────────────┐  webhook   ┌──────────────────────────────────────┐  stdin/stdout ┌───────────────┐
│ Chat no app   │◄───────────│ Canal (Teams Workflow, 202+Location) │  stream-json  │ claude -p     │
│ de mensagens  │───────────►│ Roteador de comandos e sessões       │◄─────────────►│ copilot --acp │
│ (cartões)     │  resposta  │ Pedidos com HMAC de uso único        │               │ (por sessão)  │
└───────────────┘ assíncrona │ SQLite: sessões, vínculos, cartão    │  WebSocket    ├───────────────┤
                             └──────────────────────────────────────┘◄─────────────►│ VS Code Agent │
                                                                        loopback    │ Host (AHP)    │
                                                                                    └───────────────┘
```

1. O Relay publica cartões no canal e acompanha as respostas. Não há bot próprio, ingress nem
   porta aberta.
2. Uma mensagem no cartão de composição vira um comando (`/nova`, `/status`...) ou texto
   para o agente da sessão ativa.
3. Cada pedido de permissão do agente vira um cartão com token de correlação HMAC-SHA256 de
   uso único e só é aprovado pelo respondente autorizado. Sem resposta no prazo, é recusado.
4. As conversas ficam no `~/.claude` do host, o mesmo do terminal: por isso `/terminal` e
   `/retomar` continuam a mesma conversa.

Decisão de arquitetura: [ADR-006](docs/adr/adr-006-sessao-remota-multicanal.md).

## Instalação

O Relay é distribuído pelas [releases](https://github.com/altivy-it/PocketRelay/releases):
um pacote **Native AOT** por arquitetura (`linux-x64`, `linux-arm64`), sem .NET no servidor,
com `SHA256SUMS`, SBOM SPDX e atestação de proveniência do GitHub.

| Caminho | Quando usar |
| --- | --- |
| **[Instalação pela release](docs/instalacao.md)** (recomendado) | Serviço de usuário do systemd, sem sudo. As ferramentas do agente usam tudo o que existe no host. O assistente `setup` configura, testa e inicia; `pocket-relay doctor`, `upgrade`, `rollback` e `uninstall` cuidam do resto. |
| **[Container](docs/container.md)** | O servidor não permite instalar um programa novo, mas tem Podman ou Docker. A imagem é montada do mesmo pacote e contém só o Relay; a pasta de projetos, o Claude Code e a rede do host entram por bind. |

Instalação rápida (sem sudo; leia o script antes):

```bash
curl -fsSLO https://github.com/altivy-it/PocketRelay/releases/latest/download/install.sh
curl -fsSLO https://github.com/altivy-it/PocketRelay/releases/latest/download/SHA256SUMS
sha256sum --check --ignore-missing SHA256SUMS && bash install.sh
```

Requisitos: Linux x64 ou arm64, o agente instalado e autenticado no host (Claude Code
**2.1.332** validado) e um canal configurado ([Teams](docs/canais/teams.md#1-criar-o-workflow)).

## Documentação

| Assunto | Documento |
| --- | --- |
| Comandos, um dia de uso, passar para o terminal e voltar | [docs/uso.md](docs/uso.md) |
| **Canais** | [Microsoft Teams](docs/canais/teams.md) · [tutorial do Workflow](docs/canais/teams-workflow.md) |
| **Agentes** | [Claude Code](docs/agentes/claude-code.md) (modo ausente, aliases do terminal) · [Copilot CLI](docs/agentes/copilot.md) · [VS Code Agent Host](docs/agentes/vscode-agent-host.md) |
| Configuração (`relay.env`), identidades e pareamento | [docs/configuracao.md](docs/configuracao.md) |
| Operação, backup e diagnóstico | [docs/operacao.md](docs/operacao.md) |
| Segurança | [docs/seguranca.md](docs/seguranca.md) |
| Desenvolvimento, pacote AOT, CI/CD e releases | [docs/desenvolvimento.md](docs/desenvolvimento.md) |
