# Agente VS Code Agent Host (AHP)

Para chats **existentes** do GitHub Copilot no VS Code, cujas sessões rodam no Agent Host do
servidor: o Relay se conecta ao Agent Host como cliente adicional (WebSocket em loopback,
Agent Host Protocol). Pelo canal, você escolhe um chat (`/chats`, `/conectar`), manda
mensagens para ele e responde às perguntas e aprovações **desse mesmo chat**. Tudo acontece na
mesma conversa do VS Code; o Relay não cria outra conversa nem aprova nada sozinho.

Como funciona por dentro: [explicação do conector](../worker-explanation.md). Decisão:
[ADR-004](../adr/adr-004-remote-copilot-teams.md).

## Configuração

```bash
RELAY_Relay__Agents__3__Name=vscode
RELAY_Relay__Agents__3__Type=agent-host
RELAY_Relay__AgentHost__Endpoint=ws://127.0.0.1:<porta>/
RELAY_Relay__AgentHost__TokenFile=/home/<usuario>/.config/relay/agent-host.token
# Opcional: chat fixo observado só para aprovações, sem conversa pelo canal.
# RELAY_Relay__AgentHost__ChatChannel=ahp-chat:/<id-do-chat>
```

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `AgentHost:Endpoint` | — | WebSocket do Agent Host, **somente loopback**. |
| `AgentHost:TokenFile` | — | Arquivo `0600` com o token do Agent Host. |
| `AgentHost:ChatChannel` | vazio | Opcional. Chat fixo observado só para perguntas e aprovações, `ahp-chat:/<id>` (descubra com `--list-chats`). Ele não aparece em `/chats`. |
| `AgentHost:EchoTimeout` / `ReconnectDelay` | `15 s` / `5 s` | Espera pelo eco do Agent Host e intervalo de reconexão. |

Para descobrir o endpoint, o token e o chat sem expor credenciais, siga as etapas 6 e 7 do
[tutorial do Workflow](../canais/teams-workflow.md#6-descobrir-o-agent-host-e-o-chat-desta-sessão).
Com o Relay em container, a rede do host torna o loopback acessível.

## Conduzir um chat do VS Code pelo canal

1. Abra o chat no VS Code numa pasta dentro de `Sessions:AllowedRoots` (ex.: `~/projetos/api`).
   Deixe o modo de aprovação em **default**: em autopilot o VS Code aprova sozinho e os pedidos
   não chegam ao canal.
2. No canal, `/chats` lista os chats do Agent Host nas pastas permitidas, com o id curto. Chats
   de outras pastas não aparecem e não podem ser conectados.
3. `/conectar <id>` liga o chat a uma sessão do Relay e a torna ativa na conversa. O texto que
   você enviar vira um turno nesse chat (`chat/turnStarted`), e a resposta, as ferramentas
   usadas e o fim do turno chegam ao canal. As aprovações do chat chegam sempre como cartões,
   venha o turno do canal ou do VS Code.
4. `/espelho` escolhe o que o canal mostra, e pode ser trocado a qualquer momento:
   - `teams` (padrão): só os turnos enviados pelo canal;
   - `tudo`: também os turnos iniciados no VS Code, precedidos de "💬 Mensagem no VS Code".

   O modo também pode ir no próprio `/conectar <id> tudo`. Ele fica gravado na sessão e vale a
   partir do próximo turno.
5. `/parar` interrompe o turno em andamento (`chat/turnCancelled`), inclusive um iniciado no
   VS Code. `/terminal` e `/encerrar` só param de conduzir o chat pelo canal; a conversa
   continua no VS Code, e `/retomar <id>` volta a conduzi-la.

Enquanto o chat estiver no meio de um turno, uma mensagem do canal é recusada com aviso: espere
o fim ou use `/parar`. O Agent Host fecha a conexão de tempos em tempos; o Relay reconecta
sozinho e, se o turno acabou enquanto a conexão estava fora, publica o texto final gravado no
chat. Depois de um reinício do Relay, as sessões conectadas voltam sozinhas.

## Diagnóstico

- `--list-chats` lista sessões e chats do Agent Host, somente leitura.
- `--probe-ahp-turn <ahp-chat:/id> [texto]` inicia um turno inofensivo num chat existente,
  como cliente adicional. Use somente num chat descartável, nunca num chat de trabalho.

## Limitações

- O Relay não cria chats no VS Code: o chat precisa existir e estar numa pasta permitida.
- O espelho não mostra o pensamento do modelo nem o uso de tokens; o resultado das ferramentas
  de terminal aparece só como o resumo do VS Code ("Ran `...`"), sem a saída completa.
- Só eventos de pergunta e confirmação estruturados do Agent Host viram cartões; uma pergunta
  escrita como texto comum não.
