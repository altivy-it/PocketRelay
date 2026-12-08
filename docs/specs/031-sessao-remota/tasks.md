# Tarefas: sessão remota de agentes pelo app de mensagens

**Plano**: [plan.md](plan.md) | **ADR**: [ADR-006](../../adr/adr-006-sessao-remota-multicanal.md)
As fases 0 e 1 (diagnósticos, Teams Workflow e conector do Agent Host) foram concluídas.

**Situação em 2026-12-08 (0.9.0):** fases 2, 3, 5 e 7 concluídas e ADR-006 aceito. O plano
fica em espera por decisão do usuário. Itens abertos: S3-10 (channels, bloqueado pela
organização), fase 4 (Telegram, Slack e WhatsApp, em espera pela D3) e fase 6 (Codex, depende
de conta aprovada).

## Fase 2: Sessões e canais

- [x] S2-01a D1: nome do produto **Altivy Pocket Relay** (2026-11-30).
- [x] S2-01 D2: SQLite aprovado; D3: somente Teams (2026-11-30).
- [x] S2-01b Reestruturar a solução em `Altivy.PocketRelay.*` (Domain, Application,
  Channels.Teams, Agents.AgentHost, Host) e renomear o repositório para `PocketRelay`.
- [x] S2-02 Modelo de conversa (`UserMessage`, `AgentText`, `ToolActivity`,
  `PermissionRequest`, `Question`, `TurnCompleted`, `SessionState`, `Error`) com testes de
  serialização.
- [x] S2-03 `IAgentConnector` a partir de `IInteractionSource` (iniciar, retomar, enviar
  mensagem, interromper, encerrar, eventos); `AgentHostSource` adaptado sem mudar o
  comportamento atual.
- [x] S2-04 `IChannelConnector` a partir de `WorkflowWebhookClient` (enviar evento,
  receber mensagem, clique e comando); limites por canal (tamanho, taxa).
  - 2026-11-30 (S2-03/S2-04): `IAgentConnector` com capacidades (`Approvals`, `Questions`,
    `Conversation`, `Notifications`), `IInteractionSource` e `IConversationalAgent`, catálogo de
    agentes e `IConversationBus`. `IChannelConnector` com `AskAsync` (resposta bruta) e
    `SendAsync` (avisos), catálogo de canais. O fluxo genérico (`InteractionCoordinator`,
    `ReplyValidator`, `AnswerMapper`) saiu do Teams para o Application; o Teams
    (`TeamsChannelConnector`) cuida só do cartão, do Workflow e de `{responder, data}`.
    Receber mensagens livres e comandos pelo canal fica para S2-06 e S2-08.
- [x] S2-05 Registro de sessões e vínculo conversa↔sessão, com persistência e recuperação
  após reinício.
  - 2026-11-30: base pronta: `AgentSession`, `ConversationBinding`, porta `ISessionStore` e
    `Altivy.PocketRelay.Persistence.Sqlite` (esquema v1, arquivo `0600`, id curto sem
    ambiguidade, recuperação após reabrir). Falta o registro de sessões em execução e a fila
    de saída.
- [x] S2-06 Roteador e comandos (`/nova`, `/sessoes`, `/usar`, `/status`, `/parar`,
  `/terminal`, `/retomar`, `/encerrar`).
  - 2026-11-30: `ConversationRouter` com fila de entradas do canal (`ChannelInput`) e
    leitura do `IConversationBus`. Remetente nao autorizado e ignorado sem resposta
    (`IIdentityPolicy`, por ora `Relay:Responder`). `/nova` so aceita pastas existentes dentro de
    `Sessions:AllowedRoots`; uma sessao tem um dono por vez; `/terminal` devolve
    `cl -d <pasta> -- --resume <id>`. Permissoes e perguntas dos agentes vao para o fluxo HMAC;
    os demais eventos vao para as conversas vinculadas. Aliases em ingles; `//` envia texto
    iniciado por `/`. Falta a entrada pelo Teams (S2-08) e um agente conversacional (fase 3).
- [x] S2-07 Identidade por canal: lista de usuários autorizados e pareamento por código
  exibido no host; registro das tentativas recusadas.
  - 2026-12-01: `IdentityRegistry` autoriza a identidade configurada (`Relay:Responder`) e as
    pareadas (tabela `identities`, esquema SQLite v3; carregadas na partida e conferidas também
    nas respostas dos cartões). `--pair [canal]` gera código de 8 dígitos, uso único, 10 min
    (`Identity:PairingCodeTimeToLive`), guardado só como hash; `/parear <código>` é o único
    comando aceito de quem não está autorizado, sem resposta quando o código é inválido, e cinco
    erros invalidam o código. `/identidades` lista e `/esquecer <id>` revoga. Tentativas
    recusadas ficam no log com id curto (hash), sem o id completo. `Identity:Pairing=false`
    desliga novos pareamentos.
- [x] S2-08 Teams como conector de canal: cartão de composição, cartão **Nova sessão** e
  ramo `relay.kind = info` no Workflow (tutorial atualizado).
  - 2026-11-30: `TeamsComposerService` mantém um cartão de composição (texto + Enviar +
    atalhos) e entrega cada resposta ao roteador como `ChannelInput`; token aleatório por
    cartão; URL de acompanhamento em `channel_state` (SQLite v2) para retomar após
    reinício. `Workflow:InfoBranch` protege avisos e continuações; `Workflow:Composer` liga a
    composição. `WorkflowPoller` comum a pedidos e composição. O cartão **Nova sessão**
    ficou dispensável: `/nova <pasta>` no cartão de composição. Falta homologar com o
    Workflow real (ramo `info`).
  - 2026-12-01: S2-05 e o ramo `info` homologados no S3-09 (R-1 a R-8): sessões e vínculos
    recuperados após reinício (R-8, `retomada=True`), processo recriado com `--resume` na
    primeira mensagem e avisos/respostas pelo ramo `info` do Workflow real. Fila de saída
    persistente não foi necessária: eventos não entregues são descartados com log.
- [x] S2-09 `Relay:Sources` passa a `Relay:Agents` e `Relay:Channels`, com leitura
  compatível do nome antigo.
  - 2026-12-01: `Relay:Agents` (mesmo formato; `Relay:Sources` ainda é lido, com aviso no log, e
    usar os dois é erro de validação) e `Relay:Channels` (`Name`, `Type`, `Enabled`; vazio =
    `teams`/`teams-workflow`; somente `teams-workflow` implementado). O nome do canal Teams vem
    da configuração; só os canais habilitados entram no catálogo; o log de partida lista agentes
    e canais.

## Fase 3: Claude Code remoto (MVP)

- [x] S3-01 Gravar mensagens reais de stream-json da versão 2.1.332 (entrada, saída,
  permissões, fim de turno, erro) e fixar o contrato em testes.
  - 2026-11-30: gravações sanitizadas em `test/.../ClaudeCode/Fixtures` (permissão aprovada,
    ferramenta recusada com dois turnos, interrupção). Confirmado: o host envia
    `control_request/initialize` antes da primeira mensagem; sem `--permission-prompt-tool stdio`
    o CLI recusa sozinho; `interrupt` encerra o turno com `aborted_streaming` e a sessão continua.
- [x] S3-02 Conector `claude-code`: processo filho supervisionado por sessão
  (`-p --input-format stream-json --output-format stream-json --include-partial-messages
  --permission-prompts host`), com `--resume <id>`.
  - 2026-11-30: projeto `Altivy.PocketRelay.Agents.ClaudeCode`; um conector por fonte
    `claude-code` habilitada. Linha de comando final: `-p --input-format stream-json
    --output-format stream-json --verbose --permission-prompts host --permission-mode manual
    --permission-prompt-tool stdio --setting-sources project --session-id|--resume <id>`
    (sem `--include-partial-messages`: o texto vem por bloco). Saída inesperada do processo
    publica erro e estado `Failed`; mensagem para sessão sem processo retoma com `--resume`.
    `--probe-claude` conferiu aprovação e recusa com o CLI real.
- [x] S3-03 Pedidos de permissão do host viram `PermissionRequest` com HMAC; resposta
  volta ao processo; falha fechada.
  - 2026-11-30: `can_use_tool` vira `ToolConfirmation` (origem = fonte, sessão do Relay e
    pasta); Aprovar devolve `allow` com a entrada original, Recusar devolve `deny`; sem
    resposta em `RequestTimeToLive`, `deny` automático; outros pedidos de controle recebem erro.
- [x] S3-04 Agregação do texto do agente em blocos e envio por partes.
  - 2026-11-30: cada bloco de texto é publicado quando o próximo começa; o último do turno
    sai com `Final`. Ferramentas viram `ToolActivity` (entrada e resultado completos); o canal
    divide por tamanho (`Cards:Continuation`).
- [x] S3-05 `/terminal` e `/retomar` com `--resume`; uma sessão com um dono por vez.
  - 2026-11-30: conector pronto (`StopAsync` fecha a entrada; `StartAsync` com `Resume`);
    homologado no `servidor-dev` (R-5 e R-6 em S3-09).
- [x] S3-06 Investigar sessões `--bg` (D6) e registrar a decisão.
  - 2026-12-01: decisão D6 no plano. `claude --bg "<prompt>"` sobe a sessão e devolve o id;
    `claude agents --json` lista `id`, `sessionId`, `cwd`, `status` e `state`
    (`waiting blocked` aguardando permissão). Não há entrada programática além do
    `attach`, então o Relay não conduz sessões `--bg`. Os hooks disparam em segundo plano:
    `Notification` (`permission_prompt`), `Stop` (com `last_assistant_message`) e
    `PermissionRequest` (`tool_name`, `tool_input`), que decide o pedido pelo
    `hookSpecificOutput.decision` (recusa confirmada; o CLI não executou a ferramenta).
    Sessões `--bg` herdam o modo de permissão do usuário (ex.: `auto` aprova sozinho).
    Pastas novas exigem aceitar a confiança uma vez no modo interativo.
- [x] S3-07 Conector `hooks` (antigas fases 3a/3b do plano 030): cliente de hook .NET 10
  Native AOT, HTTP em socket Unix `0600`, avisos e aprovações de sessões de terminal,
  modo ausente.
  - 2026-12-01: fonte `claude-hooks` (`Altivy.PocketRelay.Agents.Hooks`) e cliente
    `pocket-relay-hook` (`Altivy.PocketRelay.Hook`, Native AOT, 2,4 MB, publicado com `gcc` no
    `servidor-dev`). Protocolo de uma linha JSON por pedido em socket Unix (sem HTTP: o cliente fica
    sem dependências), pasta `0700`, socket `0600` e `SO_PEERCRED` com o mesmo UID. Modo ausente
    persistido (começa desligado; `/ausente` e `/presente`; `/status` e o cartão de composição
    mostram o modo). Ausente: `PermissionRequest` vira cartão com HMAC e a decisão volta como
    `hookSpecificOutput`; `Stop` e `Notification` (`idle_prompt`) viram avisos na conversa
    principal. Falha segura: presente, sem resposta no prazo, Relay parado ou cliente que
    desiste devolvem "sem decisão" e o pedido segue no terminal.
  - 2026-12-01, homologado no `servidor-dev` com o Teams real: fonte `terminal` ligada no
    `relay.env`; cliente e hooks instalados pela tag `pocket-relay` do
    `workstation-ansible`; `/ausente` no Teams; sessão aberta com
    `cl -d relay-homolog -- --permission-mode default`. Dois pedidos `Bash` aprovados pelo
    Teams executaram no terminal (log: `fonte terminal ... Accepted`); o `Write` de
    `r7-recusa.txt` recusado pelo Teams voltou ao Claude como "Recusado pelo usuário no Pocket
    Relay." e o arquivo não foi criado; `/presente` desligou o modo (estado removido do banco).
    Com o modo desligado, o hook respondeu em 20 ms sem decisão.
- [x] S3-08 Ansible (`workstation-ansible`, role `copilot_host`): serviço do Relay, hooks e
  alias `cl -r <id>`.
  - 2026-12-01: tag opt-in `pocket-relay` (wrapper `--enable-pocket-relay-service`) publica o
    commit limpo do clone (`dotnet publish -c Release`, pasta por commit, link `current`) e
    mantém `pocket-relay.service` de usuário com linger, `relay.env` como `EnvironmentFile` e log
    em `~/.local/state/pocketrelay/relay.log`. `cl -r <id>` retoma a conversa pelo id; o
    `/terminal` passa a devolver `cl -d <pasta> -r <id>`. Aplicado no `servidor-dev`: serviço ativo,
    volta sozinho após `kill -9`. Os hooks vieram com o S3-07: cliente e hooks do Claude Code instalados pela mesma tag
    (`workstation-ansible`).
- [x] S3-09 Homologar R-1 a R-8 com Teams no `servidor-dev` e registrar evidências.
  - 2026-11-30, Relay em tmux no `servidor-dev` (`DryRun=false`, fonte `claude`, Workflow com ramo
    `info` e cartão de composição), Claude Code 2.1.332, pasta `~/projetos/relay-homolog`:
    - R-1: `/nova ~/projetos/relay-homolog` criou a sessão `a68281fc` e respondeu o id curto.
    - R-2: mensagens pelo cartão de composição chegaram ao agente; respostas no Teams.
    - R-3: cartão com caminho e conteúdo completos; Aprovar criou `r3.txt`, Recusar não criou
      `r3-recusa.txt`. Após o primeiro clique o Teams troca o cartão ("Thanks for your
      response"), então o segundo clique não é possível pela interface; a duplicidade segue
      barrada pelo nonce de uso único (testes).
    - R-4: com a máquina local desligada, `r5.txt` foi criado pelo celular (aprovação e fim de
      turno chegaram ao Teams).
    - R-5: `/terminal` devolveu `cl -d … -- --resume <id>`; no terminal a conversa continuou
      com o histórico e criou `r6.txt` (mesma conversa `8a0c153d`, entradas `cli`).
    - R-6: depois de `/exit`, `/retomar a68281fc` trouxe a sessão de volta; o agente citou o
      `r6.txt` criado no terminal (entradas `sdk-cli` na mesma conversa).
    - R-7: coberto por testes de unidade e ponta a ponta (respondente diferente → `Forbidden`,
      sem despacho; remetente do cartão de composição ignorado e registrado; pedido do Claude
      Code sem decisão expira em `deny`). No Teams real o canal é o chat 1:1 com o bot do Flow,
      então outra pessoa não vê os cartões; a identidade é conferida como defesa adicional.
    - R-8: reinício do Relay retomou o cartão de composição aberto e a sessão (`retomada=True`)
      com histórico; nenhuma ação repetida.
  - Ajustes feitos durante a homologação: cartão de composição publicado só quando a conversa
    sossega (5 s parada, 20 s com o agente trabalhando); uma mensagem por ferramenta, sem
    repetir o que o cartão de permissão já mostrou; resposta final com duração e custo no
    rodapé; aviso da decisão (Aprovado/Recusado/expirado); pasta pelo caminho real (link para
    fora das pastas permitidas é recusado); textos acentuados; notas do CLI para o modelo
    removidas dos resultados.
- [ ] S3-10 Conversa pelo canal com sessões abertas no terminal, sem `/exit` (channels do
  Claude Code).
  - 2026-12-02: proposta do usuário: manter a sessão no terminal e conversar também pelo canal,
    sem a passagem `/exit` + `/retomar`, que reabre a conversa inteira (um único turno levou
    58 s e custou US$ 19,86 na sessão `7e071a93`). O dono único continua: não há um segundo
    processo na mesma conversa; o Relay entrega a mensagem ao processo que já está no terminal.
  - Caminho proposto: [channels](https://code.claude.com/docs/en/channels-reference.md) do
    Claude Code. Um servidor MCP local (stdio, distribuído ao lado do `pocket-relay-hook`) com a
    capacidade `experimental['claude/channel']` fala com o Relay pelo socket dos hooks: a mensagem
    do canal vira `notifications/claude/channel` (`content`, `meta` com o id curto e o
    remetente), a ferramenta `reply` devolve a resposta e, com `claude/channel/permission`, os
    pedidos de permissão também vão ao canal (vale a primeira resposta, do terminal ou do canal).
    No canal, `/conectar <id>` passa a aceitar sessões do terminal, como o S5-05 faz com os chats
    do VS Code.
  - Restrições verificadas em 2026-12-02 (Claude Code 2.1.332, login claude.ai): o recurso está
    em research preview e o contrato pode mudar; `--channels` e
    `--dangerously-load-development-channels` não aparecem no `--help` (esperado no preview); um
    servidor próprio só carrega com a flag de desenvolvimento, que pede confirmação ao abrir a
    sessão; só sessões interativas (não vale para `-p`, SDK nem `--bg`); em conta de organização
    (Team/Enterprise) o Owner precisa ligar Channels (`channelsEnabled`), e isso ainda não foi
    conferido; eventos enviados com a sessão fechada se perdem.
  - 2026-12-02, decisão do usuário: o produto não pode depender de um Owner ligar channels.
    Channels é o padrão; quando a sessão abre e o Relay percebe que o canal não foi registrado
    (organização bloqueada, flag ausente, versão sem suporte), a sessão segue no fluxo atual, sem
    erro: um dono por vez com `/exit` + `/retomar`, e aprovações pelo modo ausente (S3-07). O canal
    informa qual modo vale para a sessão (`/status` e aviso ao conectar). `tmux send-keys` fica
    fora do escopo.
  - Primeiro passo (prova): no `servidor-dev`, servidor mínimo no `.mcp.json` e
    `cl -d relay-homolog -- --dangerously-load-development-channels server:pocket-relay`;
    empurrar uma mensagem e confirmar que vira turno. Na mesma prova, descobrir como o servidor
    sabe que o canal foi registrado (a documentação diz que eventos sem registro são descartados
    em silêncio, sem confirmação). Candidatos, nesta ordem: capacidades que o Claude Code anuncia
    no `initialize` do MCP; o hook `SessionStart` informando as flags da sessão; um evento de
    verificação logo na abertura. Repetir a prova com channels bloqueado para conferir o recuo
    para o fluxo atual.
  - 2026-12-02, prova no `tux-lab` (Claude Code 2.1.332, conta **Claude Enterprise**), com um
    servidor MCP mínimo de channel (stdio, sem SDK, `experimental['claude/channel']` e
    `claude/channel/permission`, ferramenta `reply`):
    - O Claude Code abre normalmente, mas avisa "`--dangerously-load-development-channels`
      blocked by org policy · Inbound messages will be silently dropped · Have an administrator
      set `channelsEnabled: true`". O servidor continua carregado como MCP comum
      (`server/discover`, `initialize`, `tools/list` com a `reply`). Um evento
      `notifications/claude/channel` foi descartado em silêncio: nenhum turno, nenhuma chamada à
      `reply`. Nesta organização channels está bloqueado, e a S3-10 cai sempre no recuo até um
      Owner liberar.
    - `server:<nome>` só procura servidores do `.mcp.json` da pasta; com `--mcp-config` o Claude
      Code avisa "no MCP server configured with that name".
    - Detecção: o `initialize` é igual com e sem bloqueio (nenhuma capacidade de channel do
      cliente), e o hook `SessionStart` não traz o estado. O que dá para ler sem abrir sessão:
      `claude auth status` (`subscriptionType`: `enterprise` nesta conta) e as configurações
      gerenciadas em vigor (`/etc/claude-code/managed-settings.json` e `managed-settings.d/`,
      mais o cache da organização em `~/.claude/remote-settings.json`, aqui `{}`). Regra
      proposta: em conta Team/Enterprise, channels só quando `channelsEnabled` for `true` nessas
      configurações; em conta pessoal, channels com a flag de desenvolvimento. Na dúvida, recuo,
      porque o evento perdido não dá erro. O formato do cache da organização não está
      documentado; conferir a regra quando houver uma conta com channels liberado.
  - Aceite: a mensagem do Teams vira turno na sessão do terminal; a resposta e o fim do turno
    voltam ao Teams; a aprovação vale pelo canal ou pelo terminal; o terminal continua usável; sem
    a sessão aberta, o canal avisa em vez de perder a mensagem; com channels bloqueado, a sessão
    cai no fluxo atual e o canal avisa o motivo e o que usar (`/ausente`, `/exit` + `/retomar`).
  - 2026-12-03, implementação ([guia](../../agentes/claude-code.md#conversar-pelo-canal-com-a-sessão-do-terminal-channels)):
    - `pocket-relay-hook channel`: servidor MCP de channel (stdio, sem SDK, Native AOT) registrado
      no escopo do usuário (`claude mcp add -s user pocket-relay`, feito pelo `setup` e desfeito
      pelo `uninstall`). Só age quando o processo pai (`claude`) recebeu
      `--dangerously-load-development-channels server:pocket-relay` ou `--channels server:pocket-relay`;
      nas outras sessões, inclusive as `claude -p` do Relay, responde sem ferramentas nem canal.
      Anuncia a sessão ao Relay pelo socket dos hooks (`ChannelOpen` com `CLAUDE_CODE_SESSION_ID`
      e a pasta) e fica conectado; sem Relay, tenta de novo a cada 5 s.
    - Agente `terminal` (`claude-hooks`) passa a conduzir conversas existentes: `/chats` (sem
      agente, lista todos os que conduzem conversas existentes), `/conectar`, `/espelho`. A
      mensagem vira `notifications/claude/channel` (`chat_id`, `sender`), a `reply` volta como
      texto do agente, o `Stop` fecha o turno (com a última mensagem quando não houve `reply`), e a
      permissão vem por `claude/channel/permission` (o hook `PermissionRequest` da sessão conectada
      não abre um segundo cartão). Sessão fechada: o canal recebe o aviso e a sessão fica com o
      terminal.
    - Detecção pela regra proposta acima, com cache de 10 min: `/status`, o aviso de abertura e
      `/chats` dizem o modo e o motivo. Erros do agente com texto para o usuário
      (`AgentUnavailableException`) passam a aparecer no canal em vez de "veja o log".
    - Descobertas: `server:<nome>` também acha servidores no escopo do usuário (`~/.claude.json`),
      então não precisa de `.mcp.json` por projeto (o que falhava na prova era `--mcp-config`); o
      servidor MCP herda `CLAUDE_CODE_SESSION_ID` e roda na pasta da sessão; o `-e` do
      `claude mcp add` aceita vários valores e engole o nome se vier antes dele.
    - Validado: 42 testes novos (servidor MCP, detecção da flag, regra de detecção, fluxo no agente,
      ponta a ponta pelo socket real, roteador e `setup`/`uninstall`); com o Claude Code 2.1.332
      real no `tux-lab`, o binário AOT detectou a flag, anunciou a sessão com o id e a pasta reais e
      ficou inerte sem a flag. A entrega da mensagem ao modelo não foi vista: a organização bloqueia
      channels. Pendente para fechar a S3-10: homologar o aceite em conta com channels liberado
      (pessoal ou organização com `channelsEnabled`) e a regra com o cache da organização preenchido.

## Fase 4: Mais canais

- [x] S4-01 D3: somente Teams por enquanto (2026-11-30); Telegram, Slack e WhatsApp em espera.
- [ ] S4-02 Conector `telegram` (Bot API, long polling, inline keyboard).
- [ ] S4-03 Conector `slack` (Socket Mode, Block Kit).
- [ ] S4-04 Decidir D4 e, se aprovado, conector `whatsapp` (Cloud API com gateway).
- [ ] S4-05 Homologar R-1 a R-6 em cada canal habilitado.

## Fase 5: Copilot

- [x] S5-01 Verificar no AHP 1.0.0 se um cliente adicional pode iniciar turnos no chat.
  - 2026-12-01: evidência no código do Agent Host do `code` 1.146.0 (commit `69047191`,
    `agentHostMain.js`): a tabela de ações aceitas de clientes marca `chat/turnStarted` e
    `chat/toolCallConfirmed` como permitidas (`chat/delta` e `chat/responsePart` não), e o
    caminho de ações de cliente reescreve a mensagem do `chat/turnStarted` antes de iniciar o
    turno com o `clientId` do remetente. Diagnóstico `--probe-ahp-turn <chat> [texto]` pronto
    para a prova em execução, que exige um chat descartável criado no VS Code (os chats
    existentes do `servidor-dev` são de trabalho real e não são usados).
  - 2026-12-02, prova em execução no `servidor-dev` (VS Code 1.148.0, commit `661626d0`;
    Copilot CLI 1.0.118; Relay 0.4.0): chat descartável criado na janela de agentes do VS Code
    (`ahp-chat:/83a63d7f-…`, sessão `copilotcli:/038d216e-…`, conversa do SDK `bef0e156-…`).
    `--probe-ahp-turn` despachou `chat/turnStarted` com a mensagem padrão; o host aceitou o
    turno vindo do cliente adicional, o agente respondeu `ok-relay` e o turno terminou com
    `chat/turnComplete` (saída `0`). A mensagem e a resposta ficaram gravadas na conversa do
    Copilot (`events.jsonl` da sessão) e aparecem no chat do VS Code. Achado: com o chat em modo autopilot, o host
    continua sozinho (duas respostas `ok-relay` e `task_complete`) antes de concluir; para a
    S5-02 o chat precisa estar no modo de aprovação `default`, senão as permissões são
    aprovadas automaticamente e não chegam ao Teams.
- [x] S5-02 Prova SC-009 com o canal Teams: começar no chat nativo do VS Code, responder pelo
  Teams a pergunta ou aprovação do mesmo pedido e voltar à mesma conversa no VS Code
  (ADR-004). Exige um chat descartável no VS Code, como o S5-01.
  - 2026-12-02, Relay 0.4.0 (serviço de usuário) no `servidor-dev` com o Teams real; agente
    `vscode` (`agent-host`) inscrito só no chat descartável `ahp-chat:/87146aaa-…` (pasta
    `relay-homolog`, aprovação `default`, conversa do SDK `c10079e6-…`). No chat nativo do
    VS Code, "Crie o arquivo s5-02.txt com o texto ok" gerou o pedido de permissão (`shell`);
    o cartão chegou ao Teams e foi aprovado lá (`ToolConfirmation ... fonte vscode ...
    Accepted`, 26 s depois do pedido); o VS Code seguiu na mesma conversa, criou
    `s5-02.txt` (`ok`) e concluiu a resposta. Achado: o Agent Host fecha a conexão do Relay
    de tempos em tempos (`Conexao com o Agent Host encerrada (closed)`); o Relay reconecta e
    reassina sozinho, e o pedido foi entregue mesmo assim.
- [x] S5-03 Conector `acp` com `copilot --acp` (sessão, prompt, atualizações, permissões).
  - 2026-12-01: `Altivy.PocketRelay.Agents.Acp` (tipo `acp`, `Agents:N:Command`, padrão
    `copilot --acp`, sem shell). Contrato gravado do Copilot CLI 1.0.110 (`initialize` v1,
    `session/new`, `session/load` com replay do histórico, `session/prompt` com `stopReason`,
    `session/update` com `agent_message_chunk`/`tool_call`/`tool_call_update` e
    `session/request_permission` com `allow_once`/`reject_once`) em fixtures. Aprovar/Recusar
    escolhem a opção correspondente; sem resposta no prazo, `reject_once`; `/parar` envia
    `session/cancel` e cancela permissões abertas; o replay do `session/load` não é
    republicado; linhas `Info:` do Copilot não viram texto; pedidos `fs/*` e `terminal/*`
    recebem `-32601`. `/terminal` devolve `cd <pasta> && copilot --resume <id>`
    (`IConversationalAgent.TerminalCommand`, por agente). `--probe-acp` conferiu recusa e
    aprovação com o Copilot real no `servidor-dev`. Processo do agente compartilhado
    (`Application/Agents/AgentProcess`). Homologado pelo Teams no S5-04.
- [x] S5-04 Homologar R-1 a R-6 com Copilot.
  - 2026-12-02, Relay 0.3.1 (release, serviço de usuário) no `servidor-dev` com o Teams real e o
    Copilot CLI 1.0.110, pasta `relay-homolog`: R-1 `/nova relay-homolog copilot` criou a sessão
    `00eb4025` (sessão ACP `97ed49a5-…`); R-2 resposta pelo cartão de composição; R-3
    `copilot-r3.txt` aprovado pelo Teams e criado, `copilot-recusa.txt` recusado e não criado;
    R-4 `copilot-r4.txt` aprovado só pelo celular; R-5 `/terminal` e `copilot --resume <id ACP>`
    no terminal criou `copilot-r5.txt`; R-6 `/retomar 00eb4025` (log `retomada=True`) respondeu
    com o arquivo criado no terminal. Achado: o `copilot --resume` usa o id da sessão ACP, não
    o id curto do Relay; o aviso do `/terminal` passou a trazer o comando em linha própria.

- [x] S5-05 Conversa pelo canal com chats existentes do VS Code (`agent-host` conversacional).
  - 2026-12-02: decisões do usuário: o chat é escolhido pelo canal, só entre chats cujas pastas
    estão em `Sessions:AllowedRoots`; o espelho é por sessão, `teams` por padrão (só turnos
    enviados pelo canal) ou `tudo` (também os do VS Code), e pode ser trocado entre uma interação
    e outra. Implementado: `/chats`, `/conectar <chat> [agente] [teams|tudo]` e
    `/espelho [teams|tudo]`; `IAttachableAgent` no núcleo; `AgentHostConnector` com um
    `AgentHostChat` por sessão (conexão AHP e `clientId` próprios, reconexão, retomada após
    reinício) e `AhpChatTranslator` (texto por bloco, ferramentas, fim de turno, erro e
    cancelamento; turno do Relay reconhecido pelo eco do `clientId`); `/parar` envia
    `chat/turnCancelled`; `AgentHost:ChatChannel` passa a ser opcional (chat fixo só para
    aprovações); `sessions.mirror_all` no SQLite (esquema v4). Contrato gravado de um turno real
    do Agent Host 1.148.0 (`chat/turnStarted` com eco, `toolCallStart/Ready/Complete`,
    `responsePart` + `delta`, `turnComplete`) em fixture.
  - 2026-12-02, homologado no `servidor-dev` com o Teams real (build do branch, banco copiado;
    VS Code 1.148.0), chat do `relay-homolog` em aprovação `default`: `/chats` listou só os chats
    das pastas permitidas; `/conectar 87146aaa` criou a sessão `f5909d29`; "Crie o arquivo
    s05-05.txt com o texto ok" enviado pelo Teams virou turno no chat do VS Code, a permissão de
    shell foi aprovada pelo Teams (`fonte vscode ... Accepted`) e o arquivo foi criado; com
    `/espelho tudo`, a pergunta feita no VS Code chegou ao Teams como "💬 Mensagem no VS Code"
    seguida da resposta ("Turno concluído · 3.1 s"); `/espelho teams` gravou o modo e a mensagem
    seguinte do VS Code ficou só no VS Code. O Agent Host fechou a conexão várias vezes e o Relay
    reconectou sem perder a aprovação. Ajuste da homologação: turno espelhado não publica mais o
    cartão de estado ("Busy"), só o aviso da mensagem.
  - 2026-12-02, validação da `0.5.0-rc.1` no `tux-lab`: com o seletor do chat em **Auto**, os
    turnos enviados pelo Teams (sessão `30f92eb2`) falharam em menos de 50 ms com "model
    resolution leaf failed: GenericFailure, Session was not created with authentication info or
    custom provider", e o Teams mostrou "erro sem detalhes". Causas: o `chat/turnStarted` do Relay
    ia sem `message.model` (o VS Code sempre envia) e o texto do erro vem em
    `part.error.message`, que o tradutor não lia. Prova pelo AHP: com o modelo do seletor
    (`draft.model`, `auto` com a configuração) o turno concluiu em 5,7 s. Correção: o Relay envia
    o modelo do seletor, lido na assinatura e em cada reconexão, ou o do último `chat/turnStarted`
    que trouxe modelo, e mostra a mensagem de erro do host. Sem escolher modelo fixo.

## Fase 6: Codex

- [ ] S6-01 Instalar e fixar Codex CLI; decidir D5 (app-server ou ACP).
- [ ] S6-02 Conector `codex`; homologar R-1 a R-6.

## Fase 7: Operação e produto

- [x] S7-01 Serviço de usuário (Quadlet) com todos os conectores; restart e healthcheck.
  - 2026-12-07: estado de saúde no Relay. Os conectores informam o próprio estado: Teams,
    cada chat do Agent Host e o socket dos hooks. Um worker confere o banco a cada 15 s e grava
    `health.json` (`0600`). O modo `--health` lê esse arquivo e devolve `1` só com o Relay parado,
    travado ou sem banco; falhas de fora ficam degradadas e não reiniciam nada. O serviço nativo
    passou a `Type=notify` com `WatchdogSec=90`, e o `STATUS=` mostra o resumo.
  - Com Podman 5+, o setup gera o `pocketrelay.container` (Quadlet) a partir do `container.env`.
    Ele tem `HealthCmd=--health`, `HealthOnFailure=kill`, `Notify=healthy` e `Restart=always`, e
    monta Claude Code, socket dos hooks, Copilot CLI (`acp`), rede do host (Agent Host) e Teams.
    `upgrade` e `rollback` montam a imagem da versão e regeram o arquivo; se a versão nova não
    ficar saudável, voltam para a anterior. `uninstall` remove o serviço e o `doctor` mostra o
    estado e a saúde. O compose ganhou o mesmo healthcheck e o `compose.copilot.yaml`, e segue
    como caminho do Docker e do Podman 4.
  - Homologado no tux-lab (Podman 5.8.2, systemd 252) com o build da branch e cópia do banco:
    - com `SIGSTOP` no Relay, o watchdog reiniciou o serviço nativo;
    - no Quadlet, os quatro componentes ficaram saudáveis;
    - o Copilot fez um turno real pelo container, com permissão recusada;
    - o socket dos hooks respondeu ao cliente do host;
    - com `SIGSTOP` no container, o healthcheck o matou e o systemd o subiu de novo.
- [x] S7-02 Métricas e logs sem conteúdo; runbook.
  - 2026-12-07: log em uma linha por evento, com data e hora UTC (JSON opcional). O `relay.log` do
    serviço fica com `0600` e roda acima de 10 MiB, em modo `copytruncate`. O arquivo é achado pela
    saída padrão, então vale também para unidades geradas pelo Ansible. No container, o log é
    limitado a 10 MB.
  - Contadores sem conteúdo: mensagens por resultado, entregas, turnos e erros por agente, pedidos
    por resultado e quedas de componente. O worker de saúde os grava no `health.json`, e
    `--metrics` os imprime no formato do Prometheus, sem abrir portas.
  - Um teste confere os campos de todas as mensagens de log contra uma lista permitida e acusa
    `EventId` repetido (havia um: 2002). Os testes passaram a isolar o `XDG_STATE_HOME`: um host
    completo subido pela suíte gravava o `health.json` real.
  - Runbook de operação (`docs/runbooks/operacao.md`): triagem, sintomas e coleta de dados.
  - Homologado no tux-lab com o build AOT da branch e cópia do banco:
    - log com data e hora;
    - `relay.log` de 1,1 MB e `0644` rodado para `.1`, os dois com `0600`;
    - `--health` e `--metrics` com os quatro componentes saudáveis;
    - formato JSON conferido.
- [x] S7-03 Multiusuário (identidades e sessões separadas por usuário do host).
  - 2026-12-07: decisão do usuário: o caso é **um usuário do host com vários repositórios**,
    conversando pelo Teams sobre cada um. O isolamento entre usuários do host já vinha do desenho
    (serviço de usuário, banco, secrets e socket por usuário).
  - A conversa passa a acompanhar todas as sessões criadas, usadas ou endereçadas nela (tabela
    `follows`, aditiva, sem mudar `user_version`, então o rollback para a 0.7.0 continua
    abrindo o banco). Antes, ao criar ou usar outra sessão, as respostas da anterior deixavam de
    chegar ao Teams.
  - `@<repo|id> <mensagem>` envia à sessão sem mudar a ativa, e `/usar`, `/retomar` e afins
    aceitam o nome do repositório. Os cartões mostram `repositório · agente · id`, e `/sessoes`
    marca a ativa (`[ativa]`) e as acompanhadas (`[acompanhada]`). Os primeiros marcadores
    (`*` e `+`) viravam marcadores de lista no Teams e foram trocados na 0.8.0-rc.2.
  - Homologado pelo Teams na 0.8.0: `/nova` em dois repositórios, mensagem sem `@` para a ativa,
    `@<repo>` para a outra sem mudar a ativa e `/sessoes` com os dois rótulos.
- [x] S7-04 Empacotamento e licença do produto.
  - 2026-12-02: licença MIT; releases com pacote Native AOT `linux-x64`/`linux-arm64`, SBOM SPDX,
    `SHA256SUMS` e atestação do GitHub (Groundwork); assistente `pocket-relay setup`, `doctor`,
    `upgrade`, `rollback` e `uninstall`; instalação pelo Ansible (`workstation-ansible`, tag
    `pocket-relay`, método `release`).
- [x] S7-05 Aceite do ADR-006.
  - 2026-12-07: ADR-006 aceito com a 0.8.0, para os conectores homologados (`claude-code`, `acp`,
    `agent-host`, `hooks`, `teams-workflow`). `codex`, `slack`, `telegram` e `whatsapp` seguem
    com a homologação própria (S6-02, S4-05).
