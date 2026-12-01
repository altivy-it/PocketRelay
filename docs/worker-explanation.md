## Objetivo

O worker deixa você responder pelo Teams, inclusive no celular, às perguntas e aprovações que o Copilot faz durante uma tarefa. O agente roda em um servidor remoto (Agent Host), e você não precisa estar com o VS Code aberto.

Sem ele, quando o agente pede uma decisão ("qual ambiente?", "posso executar `dotnet test`?"), a tarefa fica parada até você voltar ao VS Code. Com ele, o pedido vira um cartão no Teams. Sua resposta volta para o **mesmo pedido, na mesma sessão** do agente, e o agente continua dali. Ele não cria outra conversa, não importa histórico e não aprova nada sozinho.

## Como funciona

```text
Agent Host (servidor, loopback) <──WebSocket/AHP──> Worker ──HTTPS──> Teams Workflow ──> cartão no seu chat
                                                       ^                                       |
                                                       └──── consulta a resposta (202+Location) ┘
```

### 1. Conexão com o Agent Host
[AgentHostWorker.cs](../src/Altivy.PocketRelay.Agents.AgentHost/AgentHostWorker.cs) abre um WebSocket em `ws://127.0.0.1:<porta>`, sempre em loopback, usando o token lido de arquivo. Em seguida:
- envia `initialize` com o próprio `clientId`;
- envia `subscribe` no chat existente (`ahp-chat:/<id>`) e recebe um **snapshot** do estado atual.

Se a conexão cair, o worker reconecta e recalcula as pendências a partir de um novo snapshot. A fonte da verdade continua sendo o host.

### 2. Detecção dos pedidos pendentes
[PendingInteractionTracker.cs](../src/Altivy.PocketRelay.Agents.AgentHost/PendingInteractionTracker.cs) acompanha os eventos do chat e mantém a lista do que está pendente.

| Evento AHP | Efeito |
| --- | --- |
| `chat/inputRequested` | Nova pergunta (texto, número, sim/não, escolha única ou múltipla) |
| `chat/toolCallReady` sem `confirmed` | Nova aprovação de ferramenta |
| `chat/inputCompleted`, `toolCallConfirmed`, `turnComplete`/`turnCancelled` | O pedido deixa de estar pendente (por exemplo, foi respondido no VS Code) |

Cada pedido é processado **uma única vez**.

### 3. Montagem do cartão
[AdaptiveCardBuilder.cs](../src/Altivy.PocketRelay.Channels.Teams/AdaptiveCardBuilder.cs) cria um Adaptive Card com:
- título, origem (interface, agente, sessão, pasta), mensagem completa e campos tipados;
- botões: Enviar, Recusar e Cancelar para perguntas; Aprovar e Recusar para ferramentas.

Cada botão leva um **token de correlação**, gerado por [CorrelationTokenService.cs](../src/Altivy.PocketRelay.Application/Security/CorrelationTokenService.cs). Ele é assinado com HMAC-SHA256, vale para um único uso, tem prazo de validade e fica amarrado à fonte, à sessão e ao pedido.

O cartão leva o conteúdo completo, sem cortes (ADR-005). Se o payload passar de `Cards:MaxCardBytes`, o conteúdo é dividido em cartões informativos numerados antes do cartão com os botões (`Cards:Continuation=true`, exige o ramo `info` do Workflow); com a continuação desligada, o pedido não é publicado.

### 4. Publicação e espera pela resposta
[InteractionCoordinator.cs](../src/Altivy.PocketRelay.Application/Bridge/InteractionCoordinator.cs) é independente de canal e de agente: emite o token, pede a resposta ao canal ([IChannelConnector](../src/Altivy.PocketRelay.Application/Channels/IChannelConnector.cs)) e entrega a decisão à fonte ([IInteractionSource](../src/Altivy.PocketRelay.Application/Agents/IAgentConnector.cs)). No Teams, [TeamsChannelConnector.cs](../src/Altivy.PocketRelay.Channels.Teams/TeamsChannelConnector.cs) usa [WorkflowWebhookClient.cs](../src/Altivy.PocketRelay.Channels.Teams/WorkflowWebhookClient.cs) faz o POST do cartão no webhook do Teams Workflow, com Bearer. O Workflow:
- posta o cartão no seu chat;
- espera o clique;
- devolve `202` com um header `Location`.

O conector então consulta essa URL periodicamente até receber `{responder, data}` ou até o pedido expirar, e devolve ao núcleo a resposta **bruta** (quem respondeu, token, decisão, campos). Todo o tráfego é **de saída**: não há porta aberta nem ingress, e redirects não são seguidos.

### 5. Validação da resposta
[ReplyValidator.cs](../src/Altivy.PocketRelay.Application/Interactions/ReplyValidator.cs), comum a todos os canais, só aceita a resposta se todas estas condições valerem:
- o token é válido, não expirou e não foi usado antes;
- quem respondeu tem o `objectId` e o `tenantId` Entra autorizados. Essa identidade vem do conector do Teams, nunca do texto do cartão;
- os valores combinam com o tipo, a faixa e as opções da pergunta, conforme [AnswerMapper.cs](../src/Altivy.PocketRelay.Application/Interactions/AnswerMapper.cs);
- o pedido **ainda está pendente** no host.

Se alguma condição falhar, a resposta é recusada sem enviar nada ao host. Os motivos registrados são `Forbidden`, `Expired`, `Duplicate`, `RuntimeRequestGone` e similares.

### 6. Devolução ao agente
A fonte traduz a resposta neutra para o formato do agente. No Agent Host, [AgentHostSource.cs](../src/Altivy.PocketRelay.Agents.AgentHost/AgentHostSource.cs) monta a ação AHP e [AgentHostSession.cs](../src/Altivy.PocketRelay.Agents.AgentHost/AgentHostSession.cs) envia `chat/inputCompleted` ou `chat/toolCallConfirmed` no pedido original. Depois espera o host **ecoar** a ação com o seu `clientId`/`clientSeq`. Só com esse eco o pedido conta como resolvido; sem ele, o resultado fica `Unconfirmed`.

## Proteções de operação
- **DryRun ligado por padrão:** o worker só observa e registra; o envio real exige `DryRun=false` explícito.
- **Secrets apenas em arquivos `chmod 600`:** se o arquivo for legível por grupo ou outros, a inicialização aborta.
- **Logs sem conteúdo sensível:** registram só tipo, fingerprint e resultado, nunca URL, token ou texto da pergunta.
- **Container endurecido:** `network_mode: host` (por causa do loopback), filesystem read-only, `cap_drop ALL` e `no-new-privileges`.

Os testes de ponta a ponta que criei simulam exatamente esses seis passos, com Agent Host e Workflow falsos.
