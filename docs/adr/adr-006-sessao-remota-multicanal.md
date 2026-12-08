# ADR-006: Sessão remota de agentes por apps de mensagem, em infraestrutura própria

- **Status:** Aceito (2026-12-07)
- **Data:** 2026-11-30
- **Relação:** Amplia o [ADR-005](adr-005-fontes-de-agente.md) (fontes e cartão completo) e
  mantém o [ADR-004](adr-004-remote-copilot-teams.md) para o caminho Copilot no VS Code.
  Plano em [031-sessao-remota](../specs/031-sessao-remota/plan.md).

## Contexto

O Claude Code oferece o **Remote Control**: a sessão roda na máquina do desenvolvedor e
pode ser acompanhada e conduzida pelo app Claude no celular. As mensagens passam pela
infraestrutura da Anthropic, o que a organização não permite.

O Relay já leva perguntas e aprovações ao Teams e devolve a resposta à mesma sessão
(fases 0 e 1 do plano 030). Falta o resto do Remote Control: **mandar mensagens livres**
ao agente, **acompanhar a saída** em tempo real, **criar e listar sessões** e **passar a
sessão** entre o celular e o terminal. O mesmo vale para Copilot e Codex, e o canal pode
ser Teams, Slack, Telegram ou WhatsApp.

Fatos verificados no Claude Code 2.1.332 (`claude --help`):

- `-p --input-format stream-json --output-format stream-json --include-partial-messages`:
  conversa contínua com entrada e saída em JSON, sem terminal;
- `--permission-prompts host`: os pedidos de permissão são respondidos pelo processo que
  controla a sessão (o Relay);
- `--resume <id>`, `--fork-session`: a mesma conversa continua em outro processo;
- `--bg`, `claude attach|logs|stop|respawn`: sessões em segundo plano que o terminal pode
  anexar;
- `--remote-control`: o recurso equivalente da Anthropic, que este ADR substitui.

Copilot CLI 1.0.109 oferece `--acp` (Agent Client Protocol). O Agent Host do VS Code
anuncia os harnesses Copilot, Claude e Codex por AHP (R009 da spec 029).

## Decisão

1. **O Relay vira o "Remote Control" próprio**, com o nome de produto **Altivy Pocket Relay**: um serviço no host do desenvolvedor
   (`servidor-dev`) que conecta **agentes** a **canais de mensagem**, com sessões, conversa,
   aprovações, perguntas e avisos. Nenhum tráfego passa pela Anthropic além da API do
   modelo que o próprio agente já usa.
2. **Dois tipos de conector**, configurados por arquivo:
   - **conectores de agente** (`IAgentConnector`): `claude-code` (stream-json, com o Relay
     como host de permissões), `agent-host` (AHP, VS Code), `acp` (Copilot CLI e outros
     agentes com ACP), `codex` (a definir entre app-server e ACP) e `hooks` (somente
     acompanhamento de sessões de terminal);
   - **conectores de canal** (`IChannelConnector`): `teams-workflow`, `slack`, `telegram`,
     `whatsapp`.
3. **Modelo de conversa neutro**: mensagens do usuário, texto do agente, chamadas de
   ferramenta, pedidos de permissão, perguntas, fim de turno e erros. Os conectores
   traduzem de e para esse modelo; o núcleo não conhece Teams, Slack, AHP ou stream-json.
4. **Dois modos de sessão:**
   - **sessão remota**, criada e controlada pelo Relay: conversa completa pelo app;
   - **sessão acompanhada**, que continua no terminal (tmux, `cl`): o Relay só avisa e
     aprova, pelos hooks.
   A passagem entre os dois modos usa `--resume <id>` (comando `/terminal` no app e
   `cl -r` no terminal). Uma sessão só tem um dono por vez.
5. **Somente conexões de saída por padrão**: Teams (Workflow), Slack (Socket Mode) e
   Telegram (long polling) funcionam sem ingress. WhatsApp exige webhook HTTPS público e
   fica condicionado a um gateway aprovado.
6. **Identidade por canal**: cada canal tem uma lista de usuários autorizados (IDs do
   canal, não nomes) e um pareamento inicial por código exibido no host. Comandos e
   respostas de quem não estiver na lista são ignorados e registrados.
7. **Persistência local** para sessões, vínculo conversa↔sessão, cursor de eventos e
   fila de saída, num arquivo do usuário (`0600`). Escolha do formato na fase 2 (D2).
8. Invariantes mantidas: loopback para o Agent Host, secrets em arquivo `0600`, sem
   redirects, HMAC de uso único nas aprovações, falha fechada (sem resposta válida, nada
   é aprovado), conteúdo completo (ADR-005).

## Alternativas consideradas

| Alternativa | Motivo para não adotar |
| --- | --- |
| Remote Control da Anthropic (`--remote-control`) | Tráfego pela infraestrutura da Anthropic, vetado pela organização |
| Ler e digitar na tela do tmux (`capture-pane`/`send-keys`) | Frágil, sem contrato, sem auditoria; já rejeitado nos ADR-004 e 005 |
| Claude Agent SDK em Node/Python dentro do Relay | Segundo runtime; o próprio `claude` já expõe o protocolo por stdin/stdout |
| Bot do Teams (Bot Framework) desde o início | Exige endpoint público ou relay da Azure; o Workflow cobre o MVP sem ingress |
| Um serviço por canal ou por agente | Duplica sessões, identidade, segurança e operação |

## Consequências

- **Benefícios:** a experiência do Remote Control em infraestrutura própria, para vários
  agentes e vários apps, com um único serviço e um único conjunto de controles.
- **Custos:** um protocolo por agente (stream-json, AHP, ACP); limites e formatos de cada
  canal (tamanho, taxa de envio, botões); persistência e recuperação de sessões.
- **Riscos:**
  - o conteúdo completo passa pelos servidores do canal escolhido (Microsoft, Slack,
    Telegram, Meta); cada canal precisa de aprovação própria da organização;
  - o protocolo stream-json e o ACP podem mudar entre versões; versões são fixadas pelo
    Ansible e cobertas por testes de contrato;
  - controlar um agente com permissão de escrita pelo celular amplia o impacto de uma
    conta comprometida; por isso a lista de usuários, o pareamento e as aprovações com HMAC.

## Validação

Critérios R-1 a R-8 do plano 031 com Claude Code e Teams antes de aceitar o ADR; cada
conector novo (agente ou canal) é homologado à parte.

## Aceite

Aceito em 2026-12-07, com a versão 0.8.0 instalada pelo pacote de release no `servidor-dev`.
As evidências estão no [tasks.md do plano 031](../specs/031-sessao-remota/tasks.md):

- **R-1 a R-8** com Claude Code e Teams (S3-09). R-7 é coberto por testes, porque no Teams o
  canal é o chat 1:1 com o bot do Workflow e outra pessoa não vê os cartões.
- **R-1 a R-6** com Copilot, pelo `acp` (S5-03 e S5-04), e chats do VS Code pelo `agent-host` (S5-01 e S5-02).
- **Operação**: serviço de usuário e Quadlet com watchdog e healthcheck (S7-01), métricas, logs
  sem conteúdo, rotação e runbook (S7-02), vários repositórios na mesma conversa (S7-03) e
  pacote de release com `setup`, `doctor`, `upgrade` e `rollback` (S7-04).

O aceite vale para a arquitetura e para os conectores homologados: `claude-code`, `acp`,
`agent-host`, `hooks` e `teams-workflow`. Cada conector novo continua homologado à parte, como
diz a seção Validação: `codex` (S6-02), `slack` e `telegram` (S4-05), e `whatsapp` depois de um
gateway aprovado. O canal `channels` do Claude Code segue bloqueado pela organização (S3-10).
