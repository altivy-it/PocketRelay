# ADR-004: Hospedar Sessões Copilot Persistentes e Interações Teams Fora da Estação

- **Status:** Proposto
- **Data:** 2026-11-11
- **Responsáveis:** Mantenedores do Altivy Pocket Relay.
- **Escopo:** Tooling remoto de desenvolvimento; operação rootless num servidor Linux do usuário.
- **Decisão anterior afetada:** Nenhuma.

## Contexto

O desenvolvedor precisa continuar usando o **chat nativo GitHub Copilot no VS Code**, mas a sessão deve pertencer ao Agent Host do RHEL e continuar com a estação desligada. O Teams é interface adicional para responder perguntas/aprovações **dessa mesma conversa**. Aplicação própria dona de outro runtime, sessão via SDK ou somente arquivos compartilhados não atendem ao objetivo esclarecido. Mudar harness ou abrir projeto remoto não comprova, sozinho, continuidade nativa.

O servidor de referência é RHEL 9 sem GUI, com SSH, proxy e Podman rootless. A orientação mais recente permite VS Code Server headless no host e condiciona containers à ausência de degradação de performance e a volumes persistentes por usuário no servidor. Não foram verificados versão do Podman, linger, subuids, permissões, quotas, autenticação ou políticas corporativas. Nenhum hostname, tenant ou endereço privado deve ser incluído neste ADR.

Há duas decisões transversais: ownership/lifecycle da sessão e fronteira de confiança para perguntas e aprovações remotas. Isso justifica um ADR próprio.

## Alternativas Consideradas

### 1. VS Code Remote-SSH ou TUI em tmux apenas

Oferece workspace remoto e, com tmux, pode sobreviver a uma desconexão SSH. Não estabelece recuperação após boot nem interceptação estruturada de toda interação. Ferramentas fornecidas pelo editor dependem do cliente. Útil para acesso/diagnóstico, insuficiente como solução completa.

### 2. Copilot cloud agent ou sandbox hospedado pelo provedor

Pode trabalhar com estação desligada, mas execução fica fora do servidor designado e pode não alcançar Git e feeds privados. Exige avaliação de localização de dados e identidade; não é a escolha padrão para esta solicitação.

### 3. Agent Host Nativo Standalone e Cliente Teams por AHP

Direção escolhida para a prova: Agent Host nativo no RHEL por processo headless supervisionado, chat Copilot do VS Code como cliente principal e adaptador Teams como cliente adicional autenticado. A documentação descreve `code agent host` e AHP para estado/ações compartilhados entre interfaces; provar suporte real a pergunta/aprovação na versão instalada e retorno ao mesmo chat VS Code antes de implementar o adaptador definitivo. GitHub environments/SSH/tunnels são meios de conexão a homologar, não novos donos da sessão.

### 4. Aplicação Própria Dona de Outra Sessão Copilot

Alternativa anteriormente considerada, agora **descartada para esta feature** pelo objetivo esclarecido. Pode oferecer callbacks próprios e arquivos compartilhados, mas isso não substitui a sessão usada no chat nativo do desenvolvedor. Não adotar como fallback, copiar transcript ou criar outra conversa via SDK quando a integração nativa falhar.

### 5. Teams Incoming Webhook ou automação de terminal

Webhook simples cobre notificações, não autorização bidirecional completa. Automação de teclado/leitura da TUI é frágil, difícil de auditar e não oferece contrato de callback. Não adotar para governar permissões.

## Decisão Proposta

1. Fazer do **Agent Host nativo do RHEL** o dono da sessão/contexto/histórico e da execução, independente do VS Code/SSH da estação. Manter chat Copilot nativo como interface principal; VS Code Server no host é permitido sem GUI. Supervisão por serviços de usuário; containers opcionais somente sem degradação e com volumes persistentes por usuário homologados no servidor.
2. A primeira entrega é SC-009: começar no chat nativo VS Code, desligar a estação, responder pergunta/aprovação pelo Teams no pedido original, continuar no RHEL e retornar à mesma conversa VS Code sincronizada. Se isso não funcionar, bloquear G1; não adotar aplicação própria ou sessão substituta.
3. Implementar apenas adaptador cliente AHP/Teams conforme capacidades comprovadas, mantendo no host a política/arbitragem autoritativas. Metadados locais de correlação, autenticação, deduplicação e entrega não substituem conversa ou pedido nativos. Hooks/instructions não são fronteiras de segurança; aceitação local não impõe aprovação ao host.
4. Integrar Teams por app/bot e gateway autenticados, independente da estação, com acesso privado protegido ao Agent Host. A documentação descreve listener standalone local protegido por token por padrão; validar transporte/configuração na versão aprovada e não expor AHP/JSON-RPC à internet. Se só houver egress, usar gateway autorizado com canal autenticado de saída.
5. Preservar agentes como fronteiras de responsabilidade e skills como procedimentos; não converter todo prompt em agente nem duplicar regras das instructions.
6. Depois da prova positiva, dimensionar linguagem, necessidade de persistência auxiliar e localização do adaptador. Não fixar .NET 10, SQLite ou novo repositório como pré-requisito.
7. Observar encerramentos confirmados no host e notificar proativamente mesmo sem pergunta; persistir observação correlacionada/evento/outbox em transação local auxiliar, não distribuída com o host. Recuperar por snapshot/replay e deduplicar entrega sem prometer exactly-once externo ou reexecutar tarefa.

## Consequências

**Benefícios**: preserva a experiência nativa do desenvolvedor, a mesma conversa e a autoridade do Agent Host; permite continuidade sem estação e interação Teams sem criar outro motor Copilot; reutiliza regras existentes e segregação entre review/escrita.

**Custos e riscos**: capacidades/versões do Agent Host e AHP precisam ser provadas; integração Teams não vem pronta por existir protocolo. Manutenção do adaptador/gateway e eventual persistência auxiliar; políticas da organização, expiração de credenciais, host único, exposição de conteúdo em canais/relays e ferramentas dependentes de editor. Se a versão aprovada não suportar a mesma sessão, não há fallback de experiência reduzida nesta feature.

Rootless não elimina acesso aos recursos do usuário nem dispensa sandbox/restrições de rede. Persistência de conversa não garante continuidade de callback nem exactly-once de efeitos externos. Login/MFA não será solicitado pelo Teams; se necessário, o trabalho ficará bloqueado até autenticação segura.

## Migração e Validação

O gate inicial exige SC-009 completo, com correlações nativas e retorno ao mesmo chat VS Code; fakes, mesmo filesystem ou transcript não bastam. Depois dimensionar adaptador e migração ampla. Este ADR não autoriza automaticamente bibliotecas, app/ingress, retenção ou operações produtivas.

Retirada dos prompts antigos depende de equivalência e autorização. Rollback preserva diffs e estado, invalida decisões antigas e retorna a release/configuração anterior aprovada, sem afrouxar controles ou presumir que o Local continuará disponível.

## Aprovação

A direção funcional/arquitetural **nativa** e a revisão documental foram aprovadas pelo desenvolvedor em 2026-11-11. Este ADR permanece **Proposto** quanto ao desenho operacional detalhado, dependente de prova SC-009 e aceite específico após descoberta. Não presumir compatibilidade AHP/RHEL, stack/provider/localização do adaptador, autorização de instalação/acesso remoto ou homologação por essa aprovação de direção.

## Referências

- [Agent Host nativo e standalone](https://code.visualstudio.com/docs/agents/concepts/agent-host).
- [Agent Host Protocol](https://microsoft.github.io/agent-host-protocol/).
