# Operação e diagnóstico

## Operação

| Tarefa | Serviço (release) | Container (Quadlet, Podman 5+) | Container (compose) |
| --- | --- | --- | --- |
| Estado | `systemctl --user status pocket-relay.service` | `systemctl --user status pocketrelay.service` | `relay-compose ps` |
| Saúde | `pocket-relay --health` | `podman exec pocketrelay /opt/pocketrelay/Altivy.PocketRelay.Host --health` | `relay-compose exec relay /opt/pocketrelay/Altivy.PocketRelay.Host --health` |
| Log | `tail -f ~/.local/state/pocketrelay/relay.log` | `podman logs -f pocketrelay` | `relay-compose logs -f relay` |
| Reiniciar (após editar o `relay.env`) | `systemctl --user restart pocket-relay.service` | `systemctl --user restart pocketrelay.service` | `relay-compose restart relay` |
| Parar | `systemctl --user stop pocket-relay.service` | `systemctl --user stop pocketrelay.service` | `relay-compose down` |
| Conferir tudo | `pocket-relay doctor` | `pocket-relay doctor` | `pocket-relay doctor` |
| Atualizar | `pocket-relay upgrade` ([manual](instalacao.md#atualizar-voltar-versão-e-remover)) | `pocket-relay upgrade` | `pocket-relay upgrade` ([manual](container.md#operação)) |
| Voltar versão | `pocket-relay rollback` | `pocket-relay rollback` | `pocket-relay rollback` |
| Remover | `pocket-relay uninstall [--purge]` | `pocket-relay uninstall [--purge]` | `pocket-relay uninstall [--purge]` |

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

## Saúde e reinício automático

A cada 15 s (`RELAY_Relay__Health__Interval`) o Relay confere o banco e grava o estado de cada
componente em `~/.local/state/pocketrelay/health.json` (`RELAY_Relay__Health__File`; no container,
`/var/lib/pocketrelay/health.json`, dentro de `RELAY_DATA_DIR`). O arquivo é `chmod 600` e não tem
secrets nem conteúdo de mensagens.

| Componente | Saudável | Degradado (o Relay tenta de novo sozinho) |
| --- | --- | --- |
| `database` | o banco SQLite responde | não existe: sem banco o estado é **com problema** |
| `teams` | cartão de composição aberto | o Workflow recusou o cartão ou a consulta falhou |
| `agent-host`, `agent-host:<sessão>` | conectado ao chat do VS Code | VS Code fechado ou conexão caiu |
| `hooks` | socket do modo ausente aberto | (não fica degradado) |

`pocket-relay --health` (ou `--health --env-file ~/.config/relay/relay.env`, se `Health:File` for
outro) lê esse arquivo e devolve:

- **`0`** com o Relay saudável ou **degradado**: falhas de fora (Teams, VS Code) não se resolvem
  reiniciando, então não derrubam nada;
- **`1`** sem estado, com o Relay parado, com estado de mais de três intervalos (processo travado)
  ou com problema do próprio Relay (banco inacessível).

Quem usa isso:

- **Serviço:** a unidade é `Type=notify` com `WatchdogSec=90`. O Relay avisa o systemd quando
  terminou de iniciar e renova o watchdog a cada verificação, mas só enquanto nada está com
  problema. Sem renovação (Relay travado ou sem banco), o systemd encerra e reinicia o serviço. O
  resumo aparece em `systemctl --user status pocket-relay.service` (linha `Status:`).
- **Quadlet:** `HealthCmd` com `--health` a cada 30 s; três falhas seguidas matam o container e o
  systemd o reinicia (`Restart=always`).
- **Compose:** o mesmo healthcheck marca o container como `unhealthy` em `ps`; o compose não
  reinicia por isso (use o Quadlet para o reinício automático).
- **`pocket-relay doctor`:** mostra o estado e cada componente.

## Diagnóstico

Os modos de diagnóstico usam a mesma configuração e encerram em seguida, sem iniciar o
Relay. No serviço, passe o `relay.env` com `--env-file`
(`pocket-relay <modo> --env-file ~/.config/relay/relay.env`); no container,
`relay-compose run --rm relay <modo>`. Para conferir a instalação inteira de uma vez, use
`pocket-relay doctor`.

| Modo | O que faz | Saída |
| --- | --- | --- |
| `--health` | Lê o estado de saúde gravado pelo Relay em execução ([saúde](#saúde-e-reinício-automático)). Não contata nada. | `0` saudável ou degradado, `1` parado, travado, sem estado ou com problema |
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
