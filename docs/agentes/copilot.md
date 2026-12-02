# Agente Copilot CLI (ACP)

O GitHub Copilot CLI entra como agente do tipo `acp`: o Relay inicia `copilot --acp` na pasta
da sessão e fala com ele pelo **Agent Client Protocol** (JSON-RPC por stdio), sem shell. O
contrato foi gravado com o Copilot CLI **1.0.110**. Situação: pronto e homologado no Teams real
(R-1 a R-6, 2026-12-02).

## Configuração

```bash
RELAY_Relay__Agents__2__Name=copilot
RELAY_Relay__Agents__2__Type=acp
RELAY_Relay__Agents__2__Command=copilot --acp
```

Os índices de `Agents` são sequenciais: use o próximo livre.

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `Agents:N:Command` | `copilot --acp` | Comando do agente ACP, separado por espaços e executado sem shell. Outros agentes ACP funcionam do mesmo jeito. |
| `Acp:StartTimeout` / `Acp:StopTimeout` | `00:01:00` / `00:00:10` | Prazo para negociar e criar ou carregar a sessão ACP, e para o processo sair. |

O Copilot CLI precisa estar instalado e autenticado no host (ou na imagem, em
[container](../container.md#ferramentas-do-agente)).

## Uso

- `/nova <pasta> copilot` cria a sessão; mensagens e aprovações funcionam como no
  [uso](../uso.md). Cada `session/request_permission` vira um cartão **Aprovar/Recusar**
  (`allow_once`/`reject_once`); sem resposta no prazo, é recusado.
- `/terminal` devolve `cd <pasta> && copilot --resume <id>`, com o id da sessão do **Copilot**
  (um UUID). O id curto da linha "Para trazer de volta: /retomar <id>" é do Relay e só vale no
  canal. `/retomar` recarrega a sessão (`session/load`) sem repetir o histórico no canal.
- `/parar` envia `session/cancel` e cancela o pedido de permissão pendente.

Confira sem o canal com `--probe-acp <pasta>` ([diagnóstico](../operacao.md#diagnóstico)).
