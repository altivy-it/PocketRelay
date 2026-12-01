# CI/CD do Altivy Pocket Relay

Arquivo gerenciado pelo Altivy.Groundwork (componente `ci`). Não edite: mudanças no
processo são feitas no catálogo do Groundwork e chegam ao projeto por `groundwork update`.

## Fluxo

1. Todo PR e merge group para `main` executam `.github/workflows/ci.yml`, que chama
   `gw-pr-hygiene.yml` (título Conventional Commit, actionlint e arquivos gerenciados),
   `gw-gitleaks.yml` (histórico completo) e os jobs do projeto.
2. O job `Result` do `ci.yml` agrega todos os jobs obrigatórios e é o **único check
   obrigatório** da branch padrão.
3. O merge é sempre squash: o título do PR vira a mensagem do commit e decide se a mudança
   é releasable.
4. Na branch padrão, `gw-release.yml` executa o release-please com o GitHub App de release:
   commits releasable (`feat`, `fix`, `deps`, `perf`, `revert` ou com `!`) criam ou
   atualizam o Release PR; os demais apenas integram.
5. O merge humano do Release PR inicia o preflight privado quando
  `distributionAfterValidation` está habilitado; a publicação exige aprovação em
  `distribution` e mantém a evidência de fonte/SHA. O `publish.yml` gera e atesta o
  `release-manifest.json`; Homebrew, winget e outros registries são iniciados
  separadamente com a versão stable explícita; `post-release.yml` não faz fan-out automático.
   Antes desse merge, `gw-preview.yml` publica a candidata `vX.Y.Z-rc.N`, que é validada em
   `quality`; o `Preview gate` do Release PR exige essa validação
   ([estratégia de release](../docs/estrategia-de-release.md)).

## Workflows

| Workflow | Tipo | Função |
| --- | --- | --- |
| `ci.yml` | semente | CI do projeto e job `Result` |
| `gw-pr-hygiene.yml` | gerenciado | título do PR, impacto na release, actionlint e `Test-ManagedFiles.ps1` |
| `gw-gitleaks.yml` | gerenciado | varredura de secrets no histórico completo |
| `gw-dotnet.yml` | gerenciado | restore, build, test e pack .NET na imagem `dotnet.sdkImage` |
| `gw-node.yml` | gerenciado | install, test e build Node em imagem fixada |
| `gw-release.yml` | gerenciado | Release PR, tag, publish, manifesto atestado e auto-deploy opcional |
| `publish.yml` | semente | publicação dos artefatos da release |
| `post-release.yml` | semente | distribuição que exige a release pública (por padrão, nenhuma) |
| `gw-preview.yml` | gerenciado | candidata `vX.Y.Z-rc.N` do Release PR, prerelease atestada e validação em `quality` |
| `gw-github-assets.yml` | gerenciado | assets da GitHub Release idempotentes por SHA-256 |
| `gw-native-aot.yml` | gerenciado | build nativo por RID, pacotes `.tar.gz`/`.zip`, SBOM SPDX e checksums agregados |

Arquivos **gerenciados** (`gw-*.yml`, `tools/scripts/ci/*`, este documento e os runbooks
padrão) têm SHA-256 registrado em `.groundwork/manifest.json`; `Test-ManagedFiles.ps1`
reprova o PR que os altera. A regra vale para os componentes de CI/CD; arquivos de `core`,
`secret-scanning` e `speckit` admitem personalização, reconciliada pelo `groundwork update`.
Arquivos **semente** são criados uma vez e pertencem ao projeto.

## Contratos das sementes

- `.github/ci-cd.json`: `defaultBranch`, `commitScopes`, `dotnet.sdkImage`, `dotnet.solution`,
  `versionFiles`, `publishSnapshots`, `preview` (`enabled`, `suffix`, `requiredForRelease`,
  `acceptance`), `deploy.environments`, `deploy.previewEnvironment`, `deploy.autoDeployEnvironment`,
  `nuget` (`feed`, `rcFeed`, `auth`), `distributionAfterValidation`, `attestations` e `rollbackMinimumVersion`. É lido pelos
  workflows e scripts gerenciados. Bloco `preview` ausente desliga as candidatas; bloco `nuget`
  ausente equivale a `github` e `apikey`.
- `distributionAfterValidation`: padrão `false`. Com `true`, o `gw-release.yml` e o
  `gw-preview.yml` chamam `publish.yml` em duas fases: `preflight` compila e testa sem publicar,
  a aprovação `distribution` aponta para o run com os artifacts privados, e `publish_only` anexa
  exatamente esses artifacts sem rebuild. Só habilite quando a semente `publish.yml` do projeto
  implementar os dois modos; a semente genérica falha fechado se não houver suporte.
- `attestations`: padrão `true`. Use `false` somente quando o plano do GitHub não oferece atestação
  de artefatos (repositório privado fora do Enterprise Cloud). Com `false`, manifesto, imagens e
  assets não são atestados, o manifesto registra `"attestation": "none"` e o guard de deploy recusa
  a release. Campo ausente equivale a `true`; qualquer valor que não seja booleano falha o workflow.
- `ci.yml`: todo job do projeto entra em `needs` do job `Result`; o CI funciona sem secrets,
  pois PRs do Dependabot não os recebem.
- `nativeAot` em `.github/ci-cd.json`: `dotnet.sdkImage`, projeto `.csproj`, RIDs nativos, nome/publisher/namespace SPDX
  arquivos legais e `smokeScript`. O perfil exige também `dotnet.solution` para os testes unitários e
  usa `preview.acceptance=approval` por padrão, permitindo override explícito por projeto.
  `gw-native-aot.yml` compila e empacota cada RID em runner nativo, executa o smoke script com
  `-Rid`/`-ReleaseDirectory`, usa toolchain Linux containerizada com imagens por digest, gera `.tar.gz`
  para Linux/macOS ou `.zip` para Windows, SBOM SPDX e
  um `SHA256SUMS` agregado. A stable e a RC
  agregam esse artifact antes do gate de distribuição; `republish` baixa assets históricos, compila
  apenas RIDs com pacote/SBOM ausente e preserva arquivos existentes. O `.deb` não é obrigatório.
- `publish.yml`: `workflow_call` com `tag`, `version`, `republish`, `preflight` e `publish_only`;
  implementações com preflight fazem build/teste sem divulgação, e a chamada `publish_only` consome
  o artifact privado do mesmo run depois da autorização. O modo padrão continua publicando uma vez.
  Envia artifacts `release-entries-*` com uma lista JSON de
  `{ "kind": "nuget|container|asset", "name", "reference", "digest": "sha256:..." }`.
  Em `republish`, envia somente o que falta e nunca sobrescreve artefato publicado.
- `post-release.yml`: `workflow_call` com `tag`, `version` e `republish`, executado depois que a
  release foi publicada, com `contents: read` e os secrets do repositório. Use-o para distribuição
  que baixa os assets publicados (Homebrew, winget); mantenha os passos idempotentes, pois o
  `republish` o executa de novo.
- `rollbackMinimumVersion`: atualize no mesmo PR que impedir a volta para versões anteriores
  (migração *contract*, remoção de protocolo N-1, formato de dado incompatível).

## Pré-requisitos
- GitHub App de release instalado no repositório, `vars.RELEASE_APP_ID` e o secret
  `RELEASE_APP_PRIVATE_KEY` (criados manualmente com `gh variable set` e `gh secret set`).
  Sem eles, `gw-release.yml` falha fechado.
- Environments e rulesets descritos em `.github/repository-policy.json`, aplicados com
  `groundwork github --sync` (ver [REPOSITORY-POLICY.md](REPOSITORY-POLICY.md)).

## Runbooks
- [Estratégia de release](../docs/estrategia-de-release.md)
- [Release preview](../docs/runbooks/release-preview.md)
- [Release](../docs/runbooks/release.md)
- Atualização do pipeline: `groundwork update --dry-run`, `groundwork update` e
  `groundwork github` a cada nova versão do Groundwork.
