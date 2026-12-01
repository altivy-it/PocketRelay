# Canal Microsoft Teams

O Relay fala com o Teams por um **Teams Workflow** (Power Automate) com gatilho de webhook:
publica cartões pelo Workflow e acompanha a resposta assíncrona (`202` + `Location`). Não há
bot próprio, Microsoft Graph, ingress nem porta aberta; o Relay só faz conexões de saída.

## Como aparece no Teams

Cada sessão aparece como cartões no chat com o bot do **Fluxos de trabalho**:

- **cartão de composição** sempre por último no chat: campo de texto, **Enviar** e atalhos
  (**Sessões**, **Status**, **Parar**, **Terminal**, **Ajuda**). É onde se digitam os
  [comandos](../uso.md#comandos);
- **cartão de permissão** quando o agente quer escrever um arquivo ou rodar um comando, com
  o conteúdo completo (sem cortes ou mascaramento) e **Aprovar**/**Recusar**;
- **avisos**: decisão tomada (✅ Aprovado / ⛔ Recusado / ⏱️ expirado), resultado de cada
  ferramenta e a resposta do agente com duração e custo do turno no rodapé.

Cada resposta é conferida contra a identidade Entra autorizada (object ID e tenant) e o token
de correlação HMAC-SHA256 de uso único do cartão.

## 1. Criar o Workflow

Requisitos: **Microsoft Teams** com permissão para criar um Workflow (Power Automate) com o
gatilho *When a Teams webhook request is received* e cartão que aguarda resposta, e o seu
**object ID** e **tenant ID** Entra (o respondente aceito).

Siga o [tutorial do Workflow](teams-workflow.md), etapas **2 a 4.5**:

1. escolher o destino (chat com o bot do Fluxos de trabalho);
2. obter a sua identidade Entra (etapa 3);
3. criar o gatilho, o cartão que aguarda resposta e o retorno assíncrono (4.1 a 4.3);
4. o ramo informativo `relay.kind = info` (4.4) e o cartão de composição (4.4.1);
5. guardar a URL do gatilho no arquivo `workflow.url` e anotar o hostname (4.5).

Depois, continue pela [instalação](../instalacao.md#2-baixar-e-conferir-a-release) ou pelo
[container](../container.md#2-baixar-e-conferir-a-release).

Antes de usar no dia a dia, confira o caminho completo com `--probe-teams`
([diagnóstico](../operacao.md#diagnóstico)): ele publica um pedido de aprovação sintético pelo
fluxo real e não executa nada.

## Configuração (`Workflow`, `Cards`)

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `Workflow:WebhookUrlFile` | — | Arquivo `0600` com a URL do gatilho (tratada como secret). |
| `Workflow:AllowedHost` | — | Hostname exato do gatilho. Obrigatório fora de DryRun. |
| `Workflow:AllowedPollingHosts` | — | Hostnames aceitos na URL de acompanhamento, quando diferem do gatilho. |
| `Workflow:AuthMode` | `bearer` | `url-secret` (gatilho *Anyone*, URL com `sig`, adotado para operação contínua) ou `bearer` (token de ~1 h em `BearerTokenFile`, sem renovação automática). |
| `Workflow:BearerTokenFile` | — | Arquivo `0600` com o bearer, no modo `bearer`. |
| `Workflow:InfoBranch` | `false` | `true` quando o Workflow tem o ramo `relay.kind = info` (tutorial 4.4). Sem ele não há avisos nem respostas. |
| `Workflow:Composer` | `false` | `true` mantém o cartão de composição (tutorial 4.4.1). |
| `Workflow:ComposerTimeToLive` | `1.00:00:00` | Validade de cada cartão de composição (5 min a 7 dias). |
| `Workflow:PollInterval` | `00:00:10` | Intervalo de consulta da resposta assíncrona (respeita `Retry-After`). |
| `Cards:MaxCardBytes` | `26000` | Tamanho máximo de cada cartão (4000 a 27000). O conteúdo vai sempre completo. |
| `Cards:Continuation` | `false` | Divide conteúdo grande em cartões numerados; exige `InfoBranch=true`. |

O respondente autorizado (`Responder:AllowedObjectId` e `Responder:AllowedTenantId`) e o
pareamento de outras identidades estão em [configuracao.md](../configuracao.md#respondente-autorizado-responder).

## Cartão de composição perdido

O Relay guarda o cartão de composição aberto e espera a resposta dele até
`Workflow:ComposerTimeToLive`. Se o chat foi apagado ou limpo, ou o cartão ficou muito para
cima:

- com um cartão ainda visível, envie `/novo-cartao`;
- sem nenhum cartão no chat, rode `--novo-cartao` no host (no container:
  `relay-compose run --rm relay --novo-cartao`). O Relay em execução percebe na próxima consulta
  e publica um cartão novo, sem reiniciar.

## Problemas comuns

| Sintoma | Causa provável |
| --- | --- |
| Nenhum cartão de composição no Teams | `DryRun=true`, `Workflow:Composer=false` ou URL/host do Workflow incorretos. Se o chat foi apagado, veja [cartão perdido](#cartão-de-composição-perdido). |
| Comandos funcionam mas não há respostas | Falta o ramo `relay.kind = info` ou `Workflow:InfoBranch=false`. |
| Cartões param depois de cerca de 1 hora | `AuthMode=bearer` com token expirado; use `url-secret` para operação contínua. |
| Resposta de outra pessoa é ignorada | Só a identidade configurada e as pareadas são aceitas ([pareamento](../configuracao.md#identidades-e-pareamento)). |

## Limitações

- O chat é o 1:1 com o bot do Fluxos de trabalho, então o pareamento de outras identidades só
  tem efeito em chats compartilhados.
- **Uma instância** do Relay por chat do Teams; duas disputariam o mesmo cartão de composição.
- Após o primeiro clique, o Teams substitui o cartão por "Thanks for your response"; a
  decisão aparece no aviso seguinte.
- O conteúdo das ferramentas vai completo para o chat e para o histórico de execuções do
  Workflow; ligue "Entradas/Saídas seguras" no fluxo e use o Relay só em chats que você controla.
