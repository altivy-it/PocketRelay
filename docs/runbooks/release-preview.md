# Runbook: release preview

Arquivo gerenciado pelo Altivy.Groundwork (componente `release-preview`). Não edite: mudanças vão
para o catálogo. A estratégia completa está em [../estrategia-de-release.md](../estrategia-de-release.md).

Repositório: `altivy-it/PocketRelay` · branch padrão: `main` ·
aceite: `approval`.

## 1. Gerar a candidata

1. Confirme que o Release PR está aberto e atualizado:

   ```bash
   gh pr list --repo altivy-it/PocketRelay --head release-please--branches--main
   ```

2. Dispare o workflow na branch padrão:

   ```bash
   gh workflow run gw-preview.yml --repo altivy-it/PocketRelay --ref main
   ```

3. O workflow calcula `vX.Y.Z-rc.N`, cria a tag e o rascunho privado, compila/testa os pacotes e
   disponibiliza o artifact privado `release-assets` no run. Ainda não há publicação pública.
4. Abra a execução pelo link do Environment `distribution`, baixe `release-assets`, verifique
   `SHA256SUMS` e teste o pacote. Aprove `distribution` somente depois; o workflow anexa os mesmos
   artifacts à prerelease, sem rebuild, atesta o `release-manifest.json` e não atualiza Homebrew/winget.
5. Confira:

   ```bash
   gh release view vX.Y.Z-rc.N --repo altivy-it/PocketRelay
   ```

## 2. Validar em quality

Este projeto não tem o componente `deploy`. Valide a candidata pelo procedimento do projeto e, com
ela aprovada, registre o aceite (requer `gh` com escrita no repositório):

```bash
pwsh ./tools/scripts/ci/Add-PreviewAcceptance.ps1 -Tag vX.Y.Z-rc.N -Environment quality -Repository altivy-it/PocketRelay -DefaultBranch main -RunUrl <link-da-evidência> -Actor <seu-login>
```

## 3. Promover

1. Verifique o check `Preview gate` no Release PR; ele mostra a candidata validada.
2. Faça o merge do Release PR (squash) e siga o [runbook de release](release.md).

## 4. Falhas comuns

| Sintoma | Causa provável | Ação |
| --- | --- | --- |
| `Nenhum Release PR aberto` | não há commit releasable desde a última estável | integre um `feat`/`fix` ou use `Release-As:` |
| `O Release PR #N não está sobre <sha>` | o release-please ainda não atualizou o Release PR; sem `"always-update": true` em `release-please-config.json`, um commit que não muda as notas (`ci`, `docs`, `chore`) nunca o atualiza (`remained the same` no log) | aguarde o `gw-release.yml` na `main` e dispare de novo; sem a opção, adicione-a por PR |
| `Preview gate` vermelho depois do aceite | a `main` andou e o Release PR mudou de commit-base | gere nova candidata (`rc.N+1`) e valide |
| `Preview gate` vermelho sem nova integração | o CI do Release PR não foi reexecutado | `gh run rerun <id>` na execução do CI do Release PR |
| Deploy da candidata recusado | Environment diferente de `quality` ou tag fora do padrão `-rc.N` | use `quality`; prereleases `preview.N` nunca são implantáveis |
| `production` recusado por diff | código integrado depois da candidata | nova versão com nova candidata |
| Emergência sem `quality` disponível | — | commit com rodapé `Preview-Waiver: <motivo>` desde a última estável |
