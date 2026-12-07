# Operação e diagnóstico

## Operação

| Tarefa | Serviço (release) | Container (Quadlet, Podman 5+) | Container (compose) |
| --- | --- | --- | --- |
| Estado | `systemctl --user status pocket-relay.service` | `systemctl --user status pocketrelay.service` | `relay-compose ps` |
| Saúde | `pocket-relay --health` | `podman exec pocketrelay /opt/pocketrelay/Altivy.PocketRelay.Host --health` | `relay-compose exec relay /opt/pocketrelay/Altivy.PocketRelay.Host --health` |
| Métricas | `pocket-relay --metrics` | `podman exec pocketrelay /opt/pocketrelay/Altivy.PocketRelay.Host --metrics` | `relay-compose exec relay /opt/pocketrelay/Altivy.PocketRelay.Host --metrics` |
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
- **Incidentes:** o [runbook de operação](runbooks/operacao.md) tem a triagem e o que fazer em
  cada sintoma.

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

## Logs

Uma linha por evento, com data e hora UTC, nível, origem e número do evento:

```text
2026-12-07T19:32:29.207Z info: Altivy.PocketRelay.Host.Health.HealthWorker[1101] Saúde do Relay: healthy (Relay 0.7.0: tudo funcionando).
2026-12-07T19:29:45.075Z warn: Altivy.PocketRelay.Channels.Teams.WorkflowPoller[2103] Falha de transporte com o Workflow: HttpRequestException.
```

- **Sem conteúdo:** o log nunca leva o texto das mensagens, das respostas dos agentes, dos
  comandos ou das ferramentas, nem secrets, URLs do Workflow, tokens ou identidades completas.
  Ele registra nomes (canal, agente), estados, resultados, códigos, tamanhos e ids curtos: os
  8 primeiros caracteres da sessão, o id curto da identidade (hash) e o fingerprint do pedido
  (hash). Um teste confere os campos de todas as mensagens de log a cada build.
- **Exceção em `Debug`:** com `RELAY_Logging__LogLevel__Default=Debug` no `relay.env`, o stderr dos
  agentes vai para o log e pode conter trechos do trabalho. Use só durante um diagnóstico e volte
  para `Information`.
- **Formato JSON:** um objeto JSON por linha, para ferramentas de coleta, com estas duas linhas no
  `relay.env`:

  ```bash
  RELAY_Logging__Console__FormatterName=json
  RELAY_Logging__Console__FormatterOptions__TimestampFormat=yyyy-MM-ddTHH:mm:ss.fffZ
  ```
- **Serviço:** o systemd grava em `~/.local/state/pocketrelay/relay.log`. O Relay mantém o arquivo
  com `chmod 600` e, acima de 10 MiB, copia o conteúdo para `relay.log.1` (até `.3`) e zera o
  original. Ajuste com `RELAY_Relay__Logs__MaxBytes` e `RELAY_Relay__Logs__Keep`, ou desligue com
  `RELAY_Relay__Logs__Rotate=false` (por exemplo, com `logrotate`).
- **Container:** `podman logs` lê o arquivo do driver `k8s-file`, limitado a 10 MB. Em Podman
  rootless com driver `journald`, `podman logs` pode vir vazio; use `--log-driver k8s-file` ou leia o
  journal com permissão.

## Métricas

`pocket-relay --metrics` imprime, no formato de texto do Prometheus, a saúde e os contadores que o
Relay em execução grava no `health.json` a cada verificação. O Relay não abre portas; os contadores
recomeçam do zero quando ele reinicia. Sai com `0` se o Relay está rodando e com `1` se não está
(`pocketrelay_up 0`).

| Métrica | Tipo | Rótulos | O que conta |
| --- | --- | --- | --- |
| `pocketrelay_up` | gauge | | `1` com o Relay rodando e estado recente |
| `pocketrelay_info` | gauge | `version` | versão em execução |
| `pocketrelay_start_time_seconds` | gauge | | início do Relay (Unix) |
| `pocketrelay_health_state` | gauge | | pior estado: `0` saudável, `1` degradado, `2` com problema |
| `pocketrelay_component_state` | gauge | `component` | estado de cada componente da [saúde](#saúde-e-reinício-automático) |
| `pocketrelay_channel_messages_total` | counter | `channel`, `result` | mensagens recebidas: `forwarded` (ao agente), `command`, `unauthorized` (remetente não autorizado), `failed` |
| `pocketrelay_channel_deliveries_total` | counter | `channel`, `result` | eventos entregues ao canal: `delivered`, `dryrun`, `unavailable`, `unsupported` |
| `pocketrelay_turns_total` | counter | `agent` | turnos concluídos |
| `pocketrelay_agent_errors_total` | counter | `agent` | falhas de agente mostradas no canal |
| `pocketrelay_requests_total` | counter | `kind`, `source`, `outcome` | permissões e perguntas finalizadas (`accepted`, `expired`, `forbidden`...) |
| `pocketrelay_component_failures_total` | counter | `component` | vezes que um componente deixou de estar saudável (`teams`, `agent-host`, `hooks`, `database`) |

Os rótulos levam só nomes e resultados, nunca texto, identidade, URL ou id de sessão (exceto
`component`, que traz os 8 primeiros caracteres da sessão do chat do VS Code).

Para o [textfile collector do node_exporter](https://github.com/prometheus/node_exporter#textfile-collector),
grave a saída a cada minuto num arquivo `.prom`. Por exemplo, com um timer de usuário (troque
`<pasta-do-collector>` pela pasta configurada no node_exporter):

```ini
# ~/.config/systemd/user/pocket-relay-metrics.service
[Service]
Type=oneshot
ExecStart=/bin/sh -c '%h/.local/bin/pocket-relay --metrics > <pasta-do-collector>/pocketrelay.prom.tmp; mv <pasta-do-collector>/pocketrelay.prom.tmp <pasta-do-collector>/pocketrelay.prom'

# ~/.config/systemd/user/pocket-relay-metrics.timer
[Timer]
OnBootSec=1min
OnUnitActiveSec=1min

[Install]
WantedBy=timers.target
```

`systemctl --user enable --now pocket-relay-metrics.timer`. No container, troque o comando pelo
`podman exec` da tabela de [operação](#operação).

## Diagnóstico

Os modos de diagnóstico usam a mesma configuração e encerram em seguida, sem iniciar o
Relay. No serviço, passe o `relay.env` com `--env-file`
(`pocket-relay <modo> --env-file ~/.config/relay/relay.env`); no container,
`relay-compose run --rm relay <modo>`. Para conferir a instalação inteira de uma vez, use
`pocket-relay doctor`.

| Modo | O que faz | Saída |
| --- | --- | --- |
| `--health` | Lê o estado de saúde gravado pelo Relay em execução ([saúde](#saúde-e-reinício-automático)). Não contata nada. | `0` saudável ou degradado, `1` parado, travado, sem estado ou com problema |
| `--metrics` | Imprime a saúde e os contadores no formato do Prometheus ([métricas](#métricas)). Não contata nada. | `0` com o Relay rodando, `1` parado ou sem estado |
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
| Outros sintomas | [Runbook de operação](runbooks/operacao.md). |
