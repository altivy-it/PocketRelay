# Segurança

- **Somente saída:** sem ingress, porta ou bot; o canal Teams usa um Workflow por webhook com
  host aprovado, redirects desligados e URL de acompanhamento validada. O Agent Host do VS Code
  só é acessado em loopback.
- **Só identidades autorizadas:** a configurada (object ID e tenant Entra) e as pareadas por
  código gerado no host, conferidas em cada resposta e mensagem; token de correlação
  HMAC-SHA256 de uso único, ligado ao agente e à sessão.
- **Falha fechada:** permissão sem resposta no prazo é recusada, e pedidos de controle que o
  Relay não entende recebem erro; nenhuma ferramenta é aprovada sem um clique autorizado. O
  hook das sessões do terminal nunca decide sozinho.
- **Secrets em arquivos `0600`**, nunca em variáveis, argumentos, `relay.env`,
  `container.env`, logs ou cartões. Banco SQLite e socket dos hooks também `0600`.
- **Release verificável:** cada pacote tem `SHA256SUMS`, SBOM SPDX e atestação de proveniência
  do GitHub (`gh attestation verify`).
- **Container rootless e somente leitura**, com `cap_drop: ALL` e `no-new-privileges`, contendo
  só o Relay.
- O conteúdo das ferramentas vai completo para o canal (decisão do produto, ADR-005): use o
  Relay só em chats que você controla.

Para relatar uma vulnerabilidade, veja [SECURITY.md](../.github/SECURITY.md).
