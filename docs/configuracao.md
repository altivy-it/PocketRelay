# Configuração

Toda a configuração do Relay fica no `relay.env` (variáveis `RELAY_` com `__` no lugar de
`:`, por exemplo `RELAY_Relay__Workflow__Composer=true`), no formato do `EnvironmentFile` do
systemd: `CHAVE=valor` por linha, sem `export` nem aspas. O pacote traz o
`relay.env.example` com todas as chaves comentadas; os padrões estão no `appsettings.json`.
A configuração é validada na partida: um valor inválido impede o Relay de subir e o log diz
qual.

As chaves de cada canal e agente estão no documento dele:
[Teams](canais/teams.md#configuração-workflow-cards),
[Claude Code](agentes/claude-code.md#configuração),
[Copilot CLI](agentes/copilot.md#configuração) e
[VS Code Agent Host](agentes/vscode-agent-host.md#configuração). As variáveis do compose estão
em [container.md](container.md#3-configurar).

## Geral

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `DryRun` | `true` | `true` só registra o que faria; `false` publica no canal. |
| `CorrelationKeyFile` | — | Arquivo `0600` com a chave HMAC (mínimo 32 bytes, Base64). |
| `RequestTimeToLive` | `00:15:00` | Prazo de cada pedido (entre 1 e 60 min); sem resposta, é recusado. |
| `Persistence:DatabaseFile` | `~/.local/share/pocketrelay/pocketrelay.db` | Banco SQLite (pasta `0700`, arquivo `0600`). No container: `/var/lib/pocketrelay/pocketrelay.db`. |

## Respondente autorizado (`Responder`)

| Chave | Descrição |
| --- | --- |
| `Responder:AllowedObjectId` | Object ID Entra do respondente configurado (outras identidades entram por [pareamento](#identidades-e-pareamento)). |
| `Responder:AllowedTenantId` | Tenant ID Entra desse respondente. |

Respostas e mensagens de outra identidade são ignoradas e registradas no log (com um id curto,
sem o id completo); nada é executado.

## Identidades e pareamento

Além da identidade configurada em `Responder`, outras pessoas podem ser autorizadas por
**pareamento**, sem editar a configuração: o código é gerado **no host**, então só quem tem
acesso ao servidor pode autorizar alguém.

1. No servidor: `Altivy.PocketRelay.Host --pair [canal]` (no container:
   `relay-compose run --rm relay --pair`). Sai um código de 8 dígitos, de uso único, válido por
   `Identity:PairingCodeTimeToLive` (10 min).
2. A pessoa envia `/parear <código>` pelo canal. Sem resposta = código errado, expirado ou
   já usado; cinco tentativas erradas invalidam o código.
3. Ela passa a usar comandos, mensagens e aprovações como a identidade configurada.
   `/identidades` lista quem está autorizado e `/esquecer <id>` revoga um pareamento.

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `Identity:Pairing` | `true` | `false` desliga novos pareamentos (os já feitos continuam valendo até `/esquecer`). |
| `Identity:PairingCodeTimeToLive` | `00:10:00` | Validade de cada código (1 a 60 min). |

As identidades pareadas ficam no banco do Relay (`identities`), junto com as sessões.

## Agentes (`Agents`) e canais (`Channels`)

`Agents` é a lista de agentes (`Name`, `Type`, `Enabled`); `Sources`, o nome antigo, ainda é
lido (com aviso no log), mas não pode ser usado junto com `Agents`. Lista vazia equivale a um
agente `agent-host` chamado `vscode`. Tipos implementados:

| Tipo | Documento |
| --- | --- |
| `claude-code` | [Claude Code](agentes/claude-code.md) |
| `claude-hooks` | [Sessões abertas no terminal](agentes/claude-code.md#sessões-abertas-no-terminal-modo-ausente) |
| `acp` | [Copilot CLI e outros agentes ACP](agentes/copilot.md) |
| `agent-host` | [VS Code Agent Host](agentes/vscode-agent-host.md) |

`copilot-cli` e `codex-cli` só são aceitos com `Enabled=false`.

`Channels` é a lista de canais (`Name`, `Type`, `Enabled`). Lista vazia equivale ao canal
`teams` do tipo `teams-workflow`, o único implementado ([Teams](canais/teams.md)); `telegram`,
`slack` e `whatsapp` só são aceitos com `Enabled=false`. O nome do canal fica gravado nos
vínculos conversa↔sessão: ao renomeá-lo, use `/usar <id>` para vincular de novo a sessão ativa.
