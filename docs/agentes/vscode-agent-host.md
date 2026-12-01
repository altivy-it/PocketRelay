# Agente VS Code Agent Host (AHP)

Para um chat **existente** do GitHub Copilot no VS Code, cuja sessão roda no Agent Host do
servidor: o Relay se conecta ao Agent Host como cliente adicional (WebSocket em loopback,
Agent Host Protocol) e leva ao canal as perguntas e aprovações **desse mesmo chat**. A resposta
volta para o mesmo pedido, na mesma sessão; não cria outra conversa nem aprova nada sozinho.

Como funciona por dentro: [explicação do conector](../worker-explanation.md). Decisão:
[ADR-004](../adr/adr-004-remote-copilot-teams.md).

## Configuração

```bash
RELAY_Relay__Agents__3__Name=vscode
RELAY_Relay__Agents__3__Type=agent-host
RELAY_Relay__AgentHost__Endpoint=ws://127.0.0.1:<porta>/
RELAY_Relay__AgentHost__TokenFile=/home/<usuario>/.config/relay/agent-host.token
RELAY_Relay__AgentHost__ChatChannel=ahp-chat:/<id-do-chat>
```

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `AgentHost:Endpoint` | — | WebSocket do Agent Host, **somente loopback**. |
| `AgentHost:TokenFile` | — | Arquivo `0600` com o token do Agent Host. |
| `AgentHost:ChatChannel` | — | Chat existente, `ahp-chat:/<id>` (descubra com `--list-chats`). |
| `AgentHost:EchoTimeout` / `ReconnectDelay` | `15 s` / `5 s` | Espera pelo eco do Agent Host e intervalo de reconexão. |

Para descobrir o endpoint, o token e o chat sem expor credenciais, siga as etapas 6 e 7 do
[tutorial do Workflow](../canais/teams-workflow.md#6-descobrir-o-agent-host-e-o-chat-desta-sessão).
Com o Relay em container, a rede do host torna o loopback acessível.

## Diagnóstico

- `--list-chats` lista sessões e chats do Agent Host, somente leitura.
- `--probe-ahp-turn <ahp-chat:/id> [texto]` inicia um turno inofensivo num chat existente,
  como cliente adicional. Use somente num chat descartável, nunca num chat de trabalho.

## Limitações

- O Relay responde perguntas e aprovações, mas ainda não envia mensagens livres ao chat do
  VS Code.
- Só eventos de pergunta e confirmação estruturados do Agent Host viram cartões; uma pergunta
  escrita como texto comum não.
