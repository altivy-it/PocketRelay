# Uso

Os comandos são os mesmos em qualquer canal de mensagens. Hoje o canal disponível é o
[Microsoft Teams](canais/teams.md).

## Onde digitar

Todos os comandos com `/` do Pocket Relay (`/nova`, `/terminal`, `/retomar`, `/ausente`,
`/presente`, `/status`...) vão no **cartão de composição**, no chat **Fluxos de trabalho** do
Teams: o cartão fica sempre por último no chat, com um campo de texto, o botão **Enviar** e os
atalhos **Sessões**, **Status**, **Parar**, **Terminal** e **Ajuda** (cada atalho equivale a
digitar o comando). No terminal você só cola o comando `cl …` (ou `copilot --resume …`) que o
Relay devolve e usa o `/exit` do próprio agente.

Cartão de composição sumido do chat (apagado ou limpo) ou muito lá em cima:

- com um cartão ainda visível, envie `/novo-cartao`;
- sem nenhum, rode no servidor do Relay
  `pocket-relay --novo-cartao --env-file ~/.config/relay/relay.env`: um cartão novo chega em
  instantes ([canal Teams](canais/teams.md#cartão-de-composição-perdido)).

## Duas formas de trabalhar

| Como a sessão começou | O que vai para o canal | Ausente/presente |
| --- | --- | --- |
| **Pelo canal**, com `/nova <pasta> [agente]` | Tudo: conversa, respostas, pedidos de permissão (**Aprovar**/**Recusar**) e fim de cada turno | Não se aplica |
| **No terminal** (`cl -d <pasta>`, `claude`, `claude --bg`) | Só com o modo **ausente**: pedidos de permissão viram cartões e o fim do turno e o "aguardando você" viram avisos | `/ausente` liga, `/presente` (padrão) desliga |

**Sessão pelo canal** (para trabalhar pelo celular): envie `/nova api` (Claude Code) ou
`/nova api copilot` (Copilot CLI) e escreva a tarefa no cartão de composição. Chegou ao
computador? Passe para o terminal com `/terminal` e volte com `/retomar` (seções abaixo).

**Sessão aberta no terminal** (você deixa uma tarefa rodando e sai): o modo é trocado **no
canal**, no cartão de composição:

- `/ausente` antes de sair: cada pedido de permissão das sessões do terminal vira um cartão
  **Aprovar**/**Recusar**; `/presente` ao voltar: as permissões aparecem só no terminal.
- **Troque antes de sair**: o hook consulta o modo na hora do pedido; um pedido feito enquanto
  você estava presente fica esperando no terminal.
- O modo vale para **todas** as sessões do terminal e continua depois de um reinício do Relay;
  `/status` mostra o modo, e o cartão de composição avisa quando o ausente está ligado.
- Nunca aprova sozinho: sem resposta no prazo (`RequestTimeToLive`, 15 min), o pedido volta
  para o terminal.
- Pelo canal você **responde** às permissões, mas não conversa com uma sessão aberta no
  terminal (o Claude Code não aceita mensagens de fora): para conversar pelo celular, comece
  com `/nova`.

**A sessão precisa rodar no servidor do Relay.** Os hooks (`pocket-relay-hook`) ficam no
`~/.claude/settings.json` do servidor; um Claude Code aberto na sua máquina local não chega ao
canal, mesmo com `/ausente`. Abra as sessões no servidor com `cl -d <pasta>` (o alias faz o
`ssh` e o `tmux`). O Claude Code lê os hooks só ao iniciar: uma sessão aberta antes de os hooks
serem instalados precisa ser fechada e aberta de novo. Configuração dos hooks:
[modo ausente](agentes/claude-code.md#sessões-abertas-no-terminal-modo-ausente).

## Comandos

Digite no cartão de composição e clique **Enviar** (ou use os atalhos):

| Comando | O que faz |
| --- | --- |
| `/nova <pasta> [agente]` | Cria uma sessão na pasta (relativa à pasta de projetos) e a torna ativa |
| `/sessoes` | Lista as sessões com repositório e agente (`[ativa]` e `[acompanhada]` nesta conversa) |
| `/usar <repo\|id>` | Escolhe a sessão ativa pelo nome do repositório (`/usar api`) ou pelo id; as outras continuam respondendo aqui |
| `@<repo\|id> <mensagem>` | Envia a mensagem à sessão do repositório sem mudar a ativa ([vários repositórios](#vários-repositórios)) |
| `/status` | Mostra a sessão ativa (agente, pasta, estado), o modo ausente e como as sessões do terminal conversam (channels ou fluxo atual) |
| `/parar` | Interrompe o turno em andamento; a sessão continua |
| `/terminal` | Libera a sessão para o terminal e devolve o comando para continuar lá |
| `/retomar [repo\|id]` | Traz a sessão de volta do terminal (ou de um encerramento) |
| `/encerrar` | Encerra o processo da sessão; a conversa pode ser retomada |
| `/excluir <repo\|id>` | Encerra a sessão e a remove do Relay (lista, vínculos e acompanhamentos); o histórico no agente continua ([parar e excluir](#parar-encerrar-e-excluir-sessões)) |
| `/ausente` | Liga o modo ausente: avisos e aprovações das sessões abertas no terminal chegam ao canal ([detalhes](agentes/claude-code.md#sessões-abertas-no-terminal-modo-ausente)) |
| `/presente` | Desliga o modo ausente: as sessões do terminal voltam a ser tratadas só no terminal |
| `/parear <código>` | Autoriza a sua identidade com o código gerado no host por `--pair` ([detalhes](configuracao.md#identidades-e-pareamento)) |
| `/identidades` | Lista as identidades autorizadas (configuradas e pareadas) |
| `/esquecer <id>` | Remove uma identidade pareada (id curto de `/identidades`) |
| `/chats [agente]` | Lista as conversas existentes que dá para conduzir daqui, nas pastas permitidas: chats do VS Code ([detalhes](agentes/vscode-agent-host.md#conduzir-um-chat-do-vs-code-pelo-canal)) e sessões do terminal abertas com o channel ([detalhes](agentes/claude-code.md#conversar-pelo-canal-com-a-sessão-do-terminal-channels)) |
| `/conectar <chat> [agente] [teams\|tudo]` | Liga um chat do VS Code ou uma sessão do terminal a uma sessão do Relay: as mensagens daqui vão para ela e as aprovações dela chegam aqui |
| `/espelho [teams\|tudo]` | Na sessão conectada (`/conectar`): `teams` mostra só os turnos enviados pelo canal; `tudo`, também os iniciados no VS Code ou no terminal |
| `/novo-cartao` | Publica um cartão de composição novo no fim da conversa (útil quando o atual ficou lá em cima); o anterior deixa de valer |
| `/ajuda` | Mostra a ajuda |

Qualquer outro texto vai para o agente da sessão ativa. Para enviar um texto que começa
com `/`, use `//`; com `@`, use `@@`. Os ids aceitam o prefixo curto de 8 caracteres.

## Um dia de uso

1. `/nova api`: o Relay responde `Sessão a68281fc criada com claude em .../projetos/api`.
2. Escreva a tarefa: `Rode os testes e corrija o que falhar.`
3. Para cada escrita ou comando que não seja só leitura chega um cartão de permissão.
   **Aprovar** executa uma vez; **Recusar** não executa e o agente é avisado. Comandos só
   de leitura (ex.: `ls`, `cat`) o Claude Code aprova sozinho.
4. A resposta chega com `Turno concluído · 42 s · US$ 0.15` no rodapé, e um novo cartão
   de composição aparece no fim do chat.
5. Chegou ao computador? Passe a conversa para o terminal (próxima seção) e continue de
   onde parou; depois traga de volta com `/retomar`.

Sem resposta dentro de `RequestTimeToLive` (15 min por padrão), o pedido de permissão é
recusado: nenhuma ferramenta é aprovada sem um clique autorizado.

## Vários repositórios

Uma conversa do Teams conduz várias sessões ao mesmo tempo, uma por repositório (ou mais):

1. `/nova api` e depois `/nova web`: as duas sessões rodam; a última criada fica ativa.
2. Texto sem prefixo vai para a ativa (`web`). Para falar com outra sem trocar, comece com o
   nome do repositório: `@api rode os testes`. Para trocar a ativa: `/usar api`.
3. As respostas, os fins de turno e as permissões de **todas** as sessões acompanhadas chegam
   à conversa, com o repositório no cartão: **Sessão** `api · claude · a68281fc`.
4. `/sessoes` mostra qual está ativa (`[ativa]`) e quais a conversa acompanha (`[acompanhada]`).

Com duas sessões em execução no mesmo repositório, `@api` pede o id (`@a68281fc ...`). Uma
sessão deixa de mandar mensagens quando é encerrada (`/encerrar`).

### Parar, encerrar e excluir sessões

| Para | Use | A sessão depois |
| --- | --- | --- |
| Cortar a resposta em andamento | `/parar` | Continua ativa, esperando a próxima mensagem |
| Parar o agente | `/encerrar` | Fica na lista como `Stopped`; `/retomar <repo\|id>` volta com o histórico |
| Tirar a sessão do Relay | `/excluir <repo\|id>` | Sai da lista e para de mandar mensagens; não dá para `/retomar` |
| Desligar o Relay inteiro | `systemctl --user stop pocket-relay.service` | Todas param; com `start` as sessões e vínculos voltam |

`/parar` e `/encerrar` valem para a sessão ativa: para outra, use `/usar <repo>` antes.
`/excluir` aceita qualquer sessão; se for a ativa, a conversa fica sem sessão ativa até um
`/usar` ou `/nova`. A conversa do agente não é apagada: no Claude Code, por exemplo, ela
continua em `claude --resume`.

## Passar a sessão para o terminal e voltar

São dois lugares diferentes: os comandos com `/` do Pocket Relay vão no **canal**; o
comando `cl` vai no **terminal do seu computador**.

**1. No canal, libere a sessão.** No cartão de composição, digite `/terminal` e clique
**Enviar**, ou clique no atalho **Terminal**. O Relay encerra o processo do agente que atendia
o canal e responde:

```text
Sessão 3f2a91c0 liberada para o terminal. No terminal:
cl -d /srv/projetos/minha-api -r 0f1e2d3c-4b5a-4c6d-8e7f-90a1b2c3d4e5
Para trazer de volta: /retomar 3f2a91c0
```

**2. No terminal do seu computador, continue a conversa.** Copie a linha `cl -d … -r …` do
aviso e cole num terminal, como qualquer comando:

```bash
cl -d /srv/projetos/minha-api -r 0f1e2d3c-4b5a-4c6d-8e7f-90a1b2c3d4e5
```

O `cl` é um alias da sua máquina ([aliases do terminal](agentes/claude-code.md#aliases-do-terminal)):
abre um `ssh` para o servidor do Relay, cria uma sessão `tmux` na pasta do projeto e inicia
`claude --resume <id>`. O Claude Code abre com toda a conversa feita pelo canal, e você
continua dali (revisar o diff, pedir ajustes, fazer commit). Como roda em `tmux`, a sessão
sobrevive a uma queda do `ssh`. Sem o alias, faça o mesmo à mão:

```bash
ssh <servidor>
cd /srv/projetos/minha-api
claude --resume 0f1e2d3c-4b5a-4c6d-8e7f-90a1b2c3d4e5
```

Nas sessões do Copilot CLI, o `/terminal` devolve `cd <pasta> && copilot --resume <id>`, com o id
da sessão do **Copilot** (um UUID). Não confunda com o id curto da última linha do aviso
(`/retomar 3f2a91c0`): esse é do Relay e só vale no canal.

**3. Volte para o celular.** No terminal, saia do agente com `/exit` (esse `/exit` é do
Claude Code, digitado no terminal). Depois, no canal, envie `/retomar 3f2a91c0` no cartão de
composição: a conversa volta com o que você fez no terminal.

| Comando | Onde digitar |
| --- | --- |
| `/nova`, `/terminal`, `/retomar`, `/ausente`, `/presente`, `/status`, `/parar`… | Canal, no cartão de composição |
| `cl -d <pasta> -r <id>` (ou `ssh` + `claude --resume <id>`) | Terminal do seu computador |
| `cd <pasta> && copilot --resume <id>` | Terminal do servidor (`ssh <servidor>`) |
| `/exit` | Terminal, dentro do agente |

Uma sessão tem um dono por vez: enquanto estiver com o terminal, mensagens pelo canal são
recusadas com a orientação de usar `/retomar`. Não rode `/retomar` com o agente ainda
aberto no terminal: os dois escreveriam na mesma conversa ao mesmo tempo.

## Na prática

- **Vou trabalhar pelo celular:** `/nova <pasta>` no cartão de composição.
- **Cheguei ao computador:** `/terminal` no canal e cole o `cl -d … -r …` no terminal.
- **Vou sair do computador:** `/exit` no agente e `/retomar <id>` no canal (para continuar a
  conversa pelo celular) ou, deixando uma sessão do terminal rodando, `/ausente` antes de sair e
  `/presente` ao voltar.
