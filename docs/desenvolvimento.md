# Desenvolvimento

```bash
dotnet build Altivy.PocketRelay.sln
dotnet test Altivy.PocketRelay.sln                      # unidade + ponta a ponta local
dotnet test Altivy.PocketRelay.sln --filter Category=Unit
dotnet format Altivy.PocketRelay.sln --verify-no-changes
```

- **Projetos:** `Domain` (eventos e sessões), `Application` (roteador, ponte de
  interações, validação, configuração), `Channels.Teams`, `Agents.ClaudeCode`, `Agents.Acp`,
  `Agents.Hooks`, `Agents.AgentHost`, `Persistence.Sqlite`, `Host` (composition root e
  diagnósticos) e `Hook` (cliente `pocket-relay-hook`).
- **Testes:** unitários (xUnit, Moq, Shouldly), contratos com mensagens reais gravadas do
  Claude Code 2.1.332 e do Copilot CLI 1.0.110 (`test/.../Fixtures`) e ponta a ponta local com
  Agent Host e Teams Workflow simulados.
- **Execução local** (somente para desenvolvimento):
  `set -a; . ~/.config/relay/relay.env; set +a; dotnet run --project src/Altivy.PocketRelay.Host`.
- **Novo canal** (Slack, Telegram, WhatsApp): implemente `IChannelConnector` num projeto
  `Channels.<Nome>` e documente em `docs/canais/<nome>.md`, no modelo de [Teams](canais/teams.md).

## Pacote Native AOT e container

O pacote igual ao da release sai do script do Groundwork, com toolchain cruzado em container
(Podman ou Docker):

```bash
pwsh tools/scripts/ci/Publish-NativeAot.ps1 -Rid linux-x64 -Version 0.0.0-local \
  -ProjectPath src/Altivy.PocketRelay.Host/Altivy.PocketRelay.Host.csproj -PackageName pocket-relay \
  -Publisher Altivy -NamespaceBaseUri https://github.com/altivy-it/PocketRelay \
  -SmokeScript tools/scripts/Test-NativeAot.ps1
```

A saída fica em `artifacts/native-aot/<rid>/`. O smoke (`tools/scripts/Test-NativeAot.ps1`)
confere o conteúdo e, no RID da máquina, sobe o Relay em DryRun e roda o hook. Para testar o
container com esse pacote, extraia o `.tar.gz` e siga [container.md](container.md) a partir do
passo 3; as definições ficam em `deploy/container/` e entram no pacote em `container/`.

## CI/CD e releases

Gerenciados pelo [Groundwork](../.github/CI-CD.md). O `ci.yml` roda higiene do PR, Gitleaks,
build/testes/format e o pacote Native AOT de cada RID; o único check obrigatório é `Result`.
Releases saem por release-please (Conventional Commits), com candidata `rc` aceita antes da
estável:

- [estratégia de release](estrategia-de-release.md) e [integridade](release-integrity.md);
- runbooks de [release](runbooks/release.md) e de [candidata](runbooks/release-preview.md);
- [runbook de operação](runbooks/operacao.md) (incidentes do Relay instalado).

## Decisões e planos

- ADRs: [004](adr/adr-004-remote-copilot-teams.md) (Agent Host do VS Code),
  [005](adr/adr-005-fontes-de-agente.md) (múltiplos agentes e cartão completo) e
  [006](adr/adr-006-sessao-remota-multicanal.md) (sessão remota multicanal).
- [Plano 031 e tarefas](specs/031-sessao-remota/): sessão remota multicanal, homologação R-1 a R-8.
