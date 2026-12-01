# ADR-005: Ponte Teams com multiplas fontes de agente, cartao completo e .NET 10

- **Status:** Proposto
- **Data:** 2026-11-30
- **Relacao:** Estende o [ADR-004](adr-004-remote-copilot-teams.md), que continua valido
  para a prova SC-009 do Copilot.

## Contexto

A ponte foi construida para um agente: o GitHub Copilot no Agent Host do VS Code,
via AHP. O desenvolvedor usa tambem o Claude Code CLI em sessoes tmux persistentes e
pode usar Copilot CLI e Codex. O Agent Host anuncia os harnesses Copilot, Claude e
Codex (R009 da spec 029). Os CLIs oferecem hooks: processos curtos que recebem o
evento em stdin e devolvem a decisao em stdout.

O destino no Teams e configurado pelo proprio desenvolvedor (Workflow com webhook
privado para o seu chat), e o desenvolvedor decidiu que o cartao deve trazer o
conteudo completo para decidir.

## Decisao proposta

1. **Nucleo e fontes**: a ponte separa nucleo (correlacao, validacao, cartoes,
   Workflow) de fontes (`IInteractionSource`), ligadas por
   `System.Threading.Channels`. Fontes: `agent-host` (AHP, qualquer harness, filtro
   por agente) e fontes de CLI (`claude-code`, `copilot-cli`, `codex-cli`) com
   mapeador por agente. Tudo habilitado por arquivo de configuracao.
2. **Cartao completo**: o cartao leva o conteudo integral (comando, codigo, diff,
   argumentos, pergunta). Sem truncamento, mascaramento ou ofuscacao. Conteudo acima
   do limite do Teams e dividido em cartoes de continuacao numerados. **Substitui** a
   invariante anterior "cartoes sem codigo, diff ou secrets".
3. **Somente .NET 10**: ponte e cliente de hook em C#/.NET 10. O cliente de hook e
   um binario Native AOT (`agent-teams-hook`), porque cada evento inicia um processo
   novo e precisa responder rapido sem runtime instalado.
4. **Transporte local hook -> ponte**: HTTP sobre socket Unix (`0600`, verificacao
   do UID do par) com Kestrel `ListenUnixSocket` e `HttpClient` com
   `UnixDomainSocketEndPoint`. Sem porta TCP nova e sem pacote NuGet novo.
5. **Falha fechada para a ponte**: sem resposta valida do respondente autorizado, o
   hook sai sem decisao e o agente pergunta no terminal. Nunca aprovar por omissao.
6. Demais invariantes mantidas: Agent Host somente em loopback, secrets em arquivo
   `0600`, redirects desabilitados, HMAC de uso unico, respondente unico validado pela
   identidade do conector.

## Alternativas consideradas

| Alternativa | Motivo para nao adotar |
| --- | --- |
| Cliente de hook em Python | Segundo runtime e segunda base de codigo; .NET 10 AOT resolve o tempo de inicio |
| Cliente de hook .NET com JIT | Paga o inicio do runtime a cada evento; mantido so como alternativa |
| SignalR entre hook e ponte | Feito para conexoes longas com envio do servidor; o hook e uma requisicao curta que espera uma resposta. Reservado para um cliente futuro de longa duracao |
| Channels entre processos | `System.Threading.Channels` e intra-processo; usado dentro da ponte |
| Cartao resumido ou mascarado | Rejeitado pelo desenvolvedor: impede decidir com seguranca pelo celular |
| Ler/escrever a tela do tmux | Fragil e sem contrato; ja rejeitado no ADR-004 |
| Ponte separada por agente | Duplica correlacao, cartoes, Workflow e validacao |

## Consequencias

- **Beneficios:** uma integracao Teams para qualquer agente e interface; decisao com
  todo o contexto; uma base de codigo e um runtime.
- **Custos:** migracao para .NET 10; build AOT com toolchain nativa no
  `Containerfile`; mapeador e testes por agente; acompanhar mudancas de formato dos
  hooks a cada versao.
- **Riscos:** conteudo completo (inclusive eventuais secrets presentes em comandos)
  fica no historico do Teams conforme a politica do tenant, com ciencia registrada
  do desenvolvedor; aprovacao remota amplia o impacto de uma conta Teams
  comprometida; dependencia da resposta assincrona do Workflow (mesma do ADR-004).

## Validacao

Criterios C-B1 a C-B6 do plano 030 por fonte de CLI habilitada, SC-009 da spec 029
para o Agent Host e prova equivalente por harness. Este ADR passa a Aceito apos a
homologacao real da fonte Claude Code e da fonte Agent Host com Copilot.
