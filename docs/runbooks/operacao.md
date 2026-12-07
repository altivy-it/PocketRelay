# Runbook: operação

O que fazer quando o Relay instalado não responde como esperado. Os comandos estão na forma do
serviço (`pocket-relay.service`). No container, troque `systemctl --user ... pocket-relay.service` por
`pocketrelay.service` (Quadlet) e o `relay.log` por `podman logs pocketrelay`; os modos `--health` e
`--metrics` rodam com `podman exec pocketrelay /opt/pocketrelay/Altivy.PocketRelay.Host <modo>`
([operação](../operacao.md#operação)).

## 1. Triagem

Faça nesta ordem e pare quando achar a causa:

1. **Está rodando?** `systemctl --user status pocket-relay.service`. A linha `Status:` traz o resumo
   da saúde (`tudo funcionando` ou os componentes com falha).
2. **Saúde:** `pocket-relay --health`. Cada componente aparece com `✓` (saudável), `!` (degradado:
   falha de fora, o Relay tenta de novo sozinho) ou `✗` (com problema: o próprio Relay).
3. **Instalação inteira:** `pocket-relay doctor` confere versão, configuração, secrets, agentes,
   canal e serviço.
4. **Log:** `tail -n 100 ~/.local/state/pocketrelay/relay.log`. Procure a primeira linha `fail:` ou
   `warn:` perto do horário do problema (UTC). O número entre colchetes identifica o evento.
5. **Contadores:** `pocket-relay --metrics`. Compare duas leituras com alguns minutos de intervalo:
   os contadores mostram se mensagens chegam (`channel_messages`), se as entregas falham
   (`channel_deliveries` com `result="unavailable"`) e quantas vezes um componente caiu
   (`component_failures`).

## 2. Sintomas

| Sintoma | Onde aparece | O que fazer |
| --- | --- | --- |
| O serviço não sobe | `status` em `failed`; `fail:` no começo do log | A mensagem cita a chave inválida (ex.: `Workflow:AllowedHost`, secret sem `chmod 600`). Corrija o `relay.env` e rode `pocket-relay doctor` antes de `systemctl --user restart pocket-relay.service`. |
| Reinícios seguidos | `systemctl --user status` mostra reinícios; `Saúde do Relay: unhealthy` no log | O watchdog reinicia o Relay travado ou sem banco. Veja o componente `database` no `--health`. Disco cheio ou banco bloqueado por outro processo são as causas comuns. Confira `df -h ~/.local/share` e se não há outro Relay rodando ([uma instância só](../operacao.md#operação)). |
| Nada chega ao Teams | `teams` degradado; `warn: ...WorkflowPoller[2103]` ou `...TeamsComposerService[2302]` | `HttpRequestException` costuma ser proxy (`HTTPS_PROXY` no `proxy.env` do serviço) ou rede. HTTP `401`/`403` é token ou URL do Workflow expirados. Veja os [problemas do Teams](../canais/teams.md#problemas-comuns). |
| Mensagens do Teams não têm efeito | `channel_messages_total{result="unauthorized"}` sobe | O remetente não está autorizado. Pareie a identidade com `pocket-relay --pair` ([pareamento](../configuracao.md#identidades-e-pareamento)). |
| O cartão de composição sumiu | Sem cartão no chat do Workflow | `pocket-relay --novo-cartao --env-file ~/.config/relay/relay.env`; o Relay publica um novo sem reiniciar. |
| Chat do VS Code não responde | `agent-host:<sessão>` degradado | O VS Code foi fechado ou a janela recarregou. Ao abrir de novo, o Relay reconecta sozinho em segundos. Se não voltar, confira `AgentHost:Endpoint` e o token. |
| Sessões do terminal sem aviso no Teams | `hooks` ausente no `--health` | O socket dos hooks não abriu. Veja se `/run/user/<uid>/pocketrelay/hooks.sock` existe e se o hook está instalado ([modo ausente](../agentes/claude-code.md#sessões-abertas-no-terminal-modo-ausente)). |
| Turnos falham | `agent_errors_total` sobe; erro mostrado no canal | Rode `pocket-relay --probe-claude <pasta>` ou `--probe-acp <pasta>` para reproduzir fora do canal ([diagnóstico](../operacao.md#diagnóstico)). |
| O log cresce sem parar | `relay.log` acima de 10 MiB sem `relay.log.1` | A rotação só vale quando a saída do serviço é um arquivo (`StandardOutput=append:`). Confira a unidade e `RELAY_Relay__Logs__Rotate`. |
| Versão nova com problema | Sintomas logo depois de `pocket-relay upgrade` | `pocket-relay rollback` volta para a versão anterior e reinicia. Se a versão nova migrou o banco, a anterior recusa o banco "mais novo que o suportado": restaure a cópia feita antes do upgrade (abaixo). |

Antes de cada upgrade, copie o banco com o serviço parado ou ocioso:
`cp ~/.local/share/pocketrelay/pocketrelay.db ~/.local/share/pocketrelay/pocketrelay.db.bak-pre-<versão>`.

## 3. Coletar dados para análise

O log, o `--health` e o `--metrics` não têm conteúdo de conversa nem secrets, e podem ser anexados
a um chamado. Antes de enviar:

- **Não** inclua o `relay.env`, os arquivos de secret (`*.token`, `*.key`, `workflow.url`) nem o
  banco SQLite, que guarda sessões e vínculos.
- Se o log foi gravado com `RELAY_Logging__LogLevel__Default=Debug`, revise as linhas
  `stderr do agente`, que podem ter trechos do trabalho.
- Informe a versão (linha `Versão ativa` do `pocket-relay doctor`, ou `pocketrelay_info` no `--metrics`) e o
  horário aproximado do problema em UTC.

## 4. Depois do incidente

- Volte o nível de log para `Information` se ele foi alterado.
- Confira `pocket-relay --health` (todos `✓`) e `pocket-relay doctor`.
- Registre a causa se ela exigiu uma mudança no Relay: abra uma issue com o sintoma, os eventos do
  log e os contadores, sem dados pessoais.
