# Uso

Os comandos são os mesmos em qualquer canal de mensagens. Hoje o canal disponível é o
[Microsoft Teams](canais/teams.md), onde eles são digitados no **cartão de composição**.

## Comandos

Digite no cartão de composição e clique **Enviar** (ou use os atalhos):

| Comando | O que faz |
| --- | --- |
| `/nova <pasta> [agente]` | Cria uma sessão na pasta (relativa à pasta de projetos) e a torna ativa |
| `/sessoes` | Lista as sessões (`*` = ativa nesta conversa) |
| `/usar <id>` | Escolhe a sessão ativa |
| `/status` | Mostra a sessão ativa (agente, pasta, estado) |
| `/parar` | Interrompe o turno em andamento; a sessão continua |
| `/terminal` | Libera a sessão para o terminal e devolve o comando para continuar lá |
| `/retomar [id]` | Traz a sessão de volta do terminal (ou de um encerramento) |
| `/encerrar` | Encerra o processo da sessão; a conversa pode ser retomada |
| `/ausente` | Liga o modo ausente: avisos e aprovações das sessões abertas no terminal chegam ao canal ([detalhes](agentes/claude-code.md#sessões-abertas-no-terminal-modo-ausente)) |
| `/presente` | Desliga o modo ausente: as sessões do terminal voltam a ser tratadas só no terminal |
| `/parear <código>` | Autoriza a sua identidade com o código gerado no host por `--pair` ([detalhes](configuracao.md#identidades-e-pareamento)) |
| `/identidades` | Lista as identidades autorizadas (configuradas e pareadas) |
| `/esquecer <id>` | Remove uma identidade pareada (id curto de `/identidades`) |
| `/novo-cartao` | Publica um cartão de composição novo no fim da conversa (útil quando o atual ficou lá em cima); o anterior deixa de valer |
| `/ajuda` | Mostra a ajuda |

Qualquer outro texto vai para o agente da sessão ativa. Para enviar um texto que começa
com `/`, use `//`. Os ids aceitam o prefixo curto de 8 caracteres.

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

Nas sessões do Copilot CLI, o `/terminal` devolve `copilot --resume <id>` na pasta da sessão.

**3. Volte para o celular.** No terminal, saia do agente com `/exit` (esse `/exit` é do
Claude Code, digitado no terminal). Depois, no canal, envie `/retomar 3f2a91c0` no cartão de
composição: a conversa volta com o que você fez no terminal.

| Comando | Onde digitar |
| --- | --- |
| `/nova`, `/terminal`, `/retomar`, `/status`, `/parar`… | Canal, no cartão de composição |
| `cl -d <pasta> -r <id>` (ou `ssh` + `claude --resume <id>`) | Terminal do seu computador |
| `/exit` | Terminal, dentro do Claude Code |

Uma sessão tem um dono por vez: enquanto estiver com o terminal, mensagens pelo canal são
recusadas com a orientação de usar `/retomar`. Não rode `/retomar` com o agente ainda
aberto no terminal: os dois escreveriam na mesma conversa ao mesmo tempo.
