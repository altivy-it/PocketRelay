# Altivy Pocket Relay - Instruções globais

Toda documentação produzida ou atualizada deve estar em português brasileiro (pt-BR). Preserve
comandos, identificadores, caminhos e marcadores literais exigidos pelas ferramentas.
Identificadores de código ficam em inglês.

## Contexto obrigatório

- Sessões remotas de agentes de IA (Claude Code, Copilot) pelo Teams, na sua infraestrutura.
- Projeto independente: não adicione referências a aplicações de negócio de terceiros nem a
  feeds NuGet privados. Use somente nuget.org e APIs nativas do .NET. Nova dependência exige
  aprovação explícita do desenvolvedor.
- O Relay roda como serviço do usuário (container Podman/Docker ou systemd de usuário) e é
  distribuído como pacote Native AOT (`pocket-relay-<rid>.tar.gz`). Build e execução continuam
  funcionando em Podman e Docker (`Containerfile`, `compose.yaml`) e o Host continua compatível com
  Native AOT (`IsAotCompatible`, sem warnings IL/AOT).
- Leia o [README](../README.md) antes de alterar contratos, identidade, segurança ou deployment.

## Fluxo de trabalho

1. Comece pelo comportamento, teste relacionado e módulo proprietário.
2. Declare uma hipótese local e uma validação capaz de refutá-la.
3. Faça a menor alteração coerente e valide o recorte imediatamente.
4. Valide primeiro o recorte alterado; depois execute verificações amplas proporcionais ao risco.
5. Atualize contrato, compatibilidade, migração, documentação, segurança e observabilidade quando o comportamento exigir.
6. Preserve alterações existentes e não reformate arquivos fora do escopo.

- ADRs ficam em `docs/adr/AAAA-NNNN-titulo.md`, começam como `proposed` e seguem `.github/ADR_TEMPLATE.md`.
- IA não marca ADR como `accepted` sem decisão ou evidência humana explícita e referenciada.

## Commits

- Todo commit criado ou sugerido segue [Conventional Commits](COMMIT_CONVENTIONS.md) e usa os tipos e escopos aprovados pelo projeto.
- Escreva a descrição em português brasileiro, no imperativo, iniciando com minúscula e sem ponto final, com até 90 caracteres.
- Mudanças incompatíveis usam `!` no cabeçalho e o rodapé `BREAKING CHANGE:` com impacto e migração.
- Não faça commit sem solicitação explícita. Push, publicação e deploy sempre exigem solicitação explícita.

## Invariantes de segurança do Relay

Não podem ser relaxadas sem decisão registrada em `docs/`:

- o Agent Host só é acessado em loopback;
- secrets só por arquivo `chmod 600` (chaves `*File`), nunca em variável de ambiente ou appsettings;
- redirects HTTP desabilitados;
- token de correlação HMAC de uso único;
- único respondente autorizado validado pela identidade do conector, nunca pelo texto do cartão;
- cartão completo (comando, código, diff, argumentos), sem truncamento ou mascaramento; conteúdo
  acima do limite do Teams é dividido em cartões de continuação (ADR-005).

## Regras invariáveis

- Preserve conteúdo do usuário; conflitos nunca podem causar sobrescrita silenciosa.
- Normalize e autorize paths antes de qualquer acesso ao filesystem.
- Secrets de execução ficam fora do repositório, em `~/.config/relay/` com `chmod 600` (ver README).
  Nunca crie arquivos `.env`, `.env.*`, `secrets.json`, cópias ou templates com valores reais dentro
  do repositório; `relay.env.example` só tem marcadores.
- Não leia, exiba, registre, copie ou sobrescreva arquivos de secret durante validações. Antes de mover ou gravar secrets, falhe fechado se o destino já existir.
- Não registre tokens, certificados privados, variáveis de ambiente, secrets ou logs integrais.
- O hook `.githooks/pre-commit` e o workflow `gw-gitleaks.yml` são obrigatórios; nunca use `--no-verify`. Consulte [SECRET-SCANNING.md](SECRET-SCANNING.md).
- Workflows e scripts `gw-*` e `tools/scripts/ci/` são gerenciados pelo Groundwork: não os edite localmente; mudanças vão para o catálogo. Consulte [CI-CD.md](CI-CD.md).
- Tags e pacotes novos exigem fonte atualizada, CI e Result no mesmo SHA, dependências explícitas integradas e equivalência com a candidata aceita. Revalide após aprovação; fixes comuns não ficam bloqueados por PRs independentes. Waiver não dispensa integridade da fonte.
- Preserve as guardas de release do catálogo e seus testes. Republish de estável já pública e rollback são históricos e imutáveis; não use rascunho ou remoção de gates para contornar fonte desatualizada.
- Dependências externas exigem licença permissiva, gratuita, versão fixada e manutenção verificada; registre-as em `THIRD-PARTY-NOTICES.md`.
- Nunca sugira, instale ou adicione biblioteca paga, proprietária, source-available, com licença comercial obrigatória, copyleft ou outra restrição incompatível com a distribuição MIT do Altivy Pocket Relay. Licença ausente, ambígua ou não verificada bloqueia a dependência.
- Não adicione broker, cache distribuído, microsserviço ou novo datastore sem ADR e evidência operacional.
- Mudanças de schema SQLite seguem expand-contract (versão do schema) e são testadas com banco real.

## Qualidade mínima

- Testes: xUnit, Moq e Shouldly; `[Trait("Category", "Unit")]`; nomes sem underscore. Preserve as
  versões centralizadas em `Directory.Packages.props`; trocar ou acrescentar bibliotecas de teste
  (ex.: as básicas do Groundwork, como `AutoFixture`, `Bogus` e `coverlet.collector`) exige revisão,
  verificação de licença e manutenção e a suíte passando. `xunit.runner.visualstudio` e
  `coverlet.collector` usam `PrivateAssets=all`.
- Código novo possui testes nos níveis adequados ao risco.
- Valide com `dotnet build`, `dotnet test` e `dotnet format --verify-no-changes`.
- Mudança no Host ou no cliente de hooks: valide o pacote Native AOT
  (`tools/scripts/ci/Publish-NativeAot.ps1`, que roda `tools/scripts/Test-NativeAot.ps1`).
- Para banco de dados e filesystem, use testes de integração reais, não mocks como evidência principal.
- Imagens possuem build e smoke test.
- Superfícies privilegiadas recebem threat model e revisão de segurança.
- Reviews priorizam integridade de dados, segurança, regressões, concorrência e lacunas de teste.
