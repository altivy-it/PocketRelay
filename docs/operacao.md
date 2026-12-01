# Operação e diagnóstico

## Operação

| Tarefa | Serviço (release) | Container |
| --- | --- | --- |
| Estado | `systemctl --user status pocket-relay.service` | `relay-compose ps` |
| Log | `tail -f ~/.local/state/pocketrelay/relay.log` | `relay-compose logs -f relay` |
| Reiniciar (após editar o `relay.env`) | `systemctl --user restart pocket-relay.service` | `relay-compose restart relay` |
| Parar | `systemctl --user stop pocket-relay.service` | `relay-compose down` |
| Atualizar | [instalacao.md](instalacao.md#atualizar-voltar-versão-e-remover) | [container.md](container.md#operação) |

- **Reinício é seguro:** sessões, vínculos e o cartão de composição aberto ficam no SQLite.
  Os processos dos agentes são encerrados de forma limpa e retomados com `--resume` na
  próxima mensagem, sem repetir ações.
- **Uma instância só:** não rode o serviço, o container e `dotnet run` ao mesmo tempo; eles
  disputariam o mesmo cartão de composição e publicariam pedidos em dobro.
- **Backup:** o banco (`~/.local/share/pocketrelay/pocketrelay.db`, ou `RELAY_DATA_DIR` no
  container) e `~/.config/relay` (configuração). As conversas estão em `~/.claude/projects`.
- **Logs** não contêm secrets nem o conteúdo das mensagens. Em Podman rootless com driver
  `journald`, `podman logs` pode vir vazio; use `--log-driver k8s-file` ou leia o journal
  com permissão.

## Diagnóstico

Os modos de diagnóstico usam a mesma configuração e encerram em seguida, sem iniciar o
Relay. No serviço, rode o executável com o `relay.env` carregado
(`set -a; . ~/.config/relay/relay.env; set +a; ~/.local/lib/pocketrelay/current/Altivy.PocketRelay.Host <modo>`);
no container, `relay-compose run --rm relay <modo>`.

| Modo | O que faz | Saída |
| --- | --- | --- |
| `--novo-cartao` | Descarta o registro do cartão de composição aberto. O Relay em execução percebe na próxima consulta e publica um cartão novo no chat do Workflow, sem reiniciar. Use quando o cartão sumiu do Teams (chat apagado ou limpo). | `0` descartado ou já ausente, `1` sem canal Teams |
| `--pair [canal]` | Gera o código de pareamento de uma identidade nova (8 dígitos, uso único, 10 min) para o canal informado ou o primeiro habilitado. | `0` com código, `1` pareamento desligado, `2` canal desconhecido |
| `--probe-claude <pasta> [--approve]` | Sessão real do Claude Code na pasta: pede a criação de `pocket-relay-probe.txt` e responde à permissão no terminal (recusa por padrão). Não usa o canal; custa um turno. | `0` com permissão e fim de turno, `1` falha, `2` uso incorreto |
| `--probe-acp <pasta> [--approve] [--command "copilot --acp"]` | O mesmo roteiro do `--probe-claude` com um agente ACP real (por padrão o Copilot CLI). | `0` com permissão e fim de turno, `1` falha, `2` uso incorreto |
| `--probe-teams` | Publica um pedido de aprovação sintético pelo fluxo real (cartão, HMAC, Workflow, resposta assíncrona, respondente). Não executa nada. Respeita `DryRun`. | `0` aceito ou DryRun, `1` outro resultado, `2` configuração inválida |
| `--list-chats` | Lista sessões e chats do Agent Host (somente leitura), para escolher `AgentHost:ChatChannel`. | `0` com chats, `2` sem chats, `1` falha |
| `--probe-ahp-turn <ahp-chat:/id> [texto]` | Inicia um turno inofensivo num chat **existente** do Agent Host como cliente adicional e mostra se o host aceitou e o que o agente respondeu. Use somente num chat descartável. | `0` com turno concluído, `1` recusado ou falho, `2` uso incorreto |

## Problemas comuns

| Sintoma | Causa provável |
| --- | --- |
| O Relay não sobe e o log cita uma chave | Configuração inválida (ex.: `relay.env` com aspas, secret sem `chmod 600`). |
| `Relay iniciado` não aparece no log | `DryRun`, agentes e canais aparecem nessa linha; sem ela, procure a primeira linha `fail`. |
| Problemas do canal | [Teams](canais/teams.md#problemas-comuns). |
| Problemas de sessão do agente | [Claude Code](agentes/claude-code.md#problemas-comuns). |
