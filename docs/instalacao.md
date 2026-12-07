# Instalação pela release

O Pocket Relay é instalado a partir do pacote da [release](https://github.com/altivy-it/PocketRelay/releases)
e roda como **serviço de usuário do systemd**, sem sudo, só nas pastas padrão do usuário (XDG).
O executável é **Native AOT**: não precisa de .NET instalado no servidor. As ferramentas do
agente rodam direto no host, com tudo o que está instalado nele.

Se a sua empresa não permite instalar um programa novo no servidor, use a
[instalação com container](container.md): o mesmo pacote vira uma imagem que contém só o Relay.

| Pasta | Conteúdo |
| --- | --- |
| `~/.config/relay/` | `relay.env`, secrets e `proxy.env` opcional (`0700`/`0600`) |
| `~/.config/systemd/user/pocket-relay.service` | Unidade do serviço (vem no pacote) |
| `~/.local/lib/pocketrelay/<versão>/` e `current` | Aplicação, uma pasta por versão |
| `~/.local/share/pocketrelay/pocketrelay.db` | Sessões, vínculos e cartão aberto |
| `~/.local/state/pocketrelay/relay.log` | Log do serviço |

## Requisitos

- Linux x64 ou arm64 com systemd (serviço de usuário).
- **Claude Code instalado no host** e autenticado pelo usuário (`~/.claude/.credentials.json`);
  o contrato stream-json foi validado com a versão **2.1.332**. Para o Copilot CLI ou o Agent
  Host do VS Code, veja os [agentes](agentes/).
- Um **canal de mensagens** configurado: hoje o [Microsoft Teams](canais/teams.md).
- Opcional: `gh` autenticado (`gh auth login`) para baixar e conferir a release pelo terminal.

## Instalação guiada (recomendado)

O próprio executável traz um assistente que faz os passos 3 a 5 desta página, mais os hooks do
modo ausente, sem sudo:

1. **Crie o canal** ([passo 1](#1-criar-o-canal)): o Workflow do Teams é o único passo manual.
2. **Baixe, confira e rode o `install.sh`** da release (quando ela traz o `install.sh` entre os
   assets). Ele baixa o pacote da
   arquitetura do servidor, confere o SHA-256 e, com o `gh` logado, a atestação, e abre o
   assistente. Leia o script antes de rodar:

   ```bash
   curl -fsSLO https://github.com/altivy-it/PocketRelay/releases/latest/download/install.sh
   curl -fsSLO https://github.com/altivy-it/PocketRelay/releases/latest/download/SHA256SUMS
   sha256sum --check --ignore-missing SHA256SUMS     # install.sh: OK
   less install.sh
   bash install.sh                                   # --version X.Y.Z; -- --answers <arquivo>
   ```

   Cada release traz o seu `install.sh`, que instala exatamente aquela versão. Sem `curl`, ou numa
   release sem o `install.sh`, faça à mão o que ele faz:

   ```bash
   V=$(gh release view -R altivy-it/PocketRelay --json tagName --jq .tagName | sed 's/^v//')
   RID=linux-x64           # ou linux-arm64
   D=$(mktemp -d) && cd "$D"
   gh release download "v$V" -R altivy-it/PocketRelay -p "pocket-relay-$RID.tar.gz" -p SHA256SUMS
   sha256sum --check --ignore-missing SHA256SUMS
   gh attestation verify "pocket-relay-$RID.tar.gz" -R altivy-it/PocketRelay
   mkdir pacote && tar -xzf "pocket-relay-$RID.tar.gz" -C pacote
   ./pacote/Altivy.PocketRelay.Host setup
   cd ~ && rm -r "$D"
   ```

O assistente:

- copia a versão para `~/.local/lib/pocketrelay/<versão>` e aponta `current`;
- pergunta o modo (serviço de usuário ou [container](container.md)), a URL do Workflow **sem
  mostrá-la na tela**, os IDs Entra (sugeridos pelo `az`, se estiver logado), os agentes e a pasta
  de projetos;
- gera a chave HMAC e grava `relay.env`, `workflow.url` e `correlation.key` com `chmod 600`. Se já
  existir configuração, ela só é trocada se você pedir, com cópia de segurança;
- valida com o mesmo validador do serviço e, se você quiser, envia um cartão de teste ao Teams
  e prova o Claude Code numa pasta;
- instala e inicia o serviço (ou monta a imagem e inicia o [serviço Quadlet](container.md#serviço-quadlet-podman-5-recomendado),
  ou sobe o compose), espera o Relay iniciar e tenta ligar o linger. O serviço avisa o systemd
  quando está pronto e é reiniciado se travar ([saúde](operacao.md#saúde-e-reinício-automático));
- cria o comando `~/.local/bin/pocket-relay` e, com o modo ausente, o `pocket-relay-hook` e os
  hooks no `~/.claude/settings.json`, sem apagar os seus.

Depois, o dia a dia (com `~/.local/bin` no `PATH`):

| Comando | O que faz |
| --- | --- |
| `pocket-relay doctor` | Confere versão, permissões dos secrets, configuração, agentes, serviço ou container e hooks, e diz o que corrigir. Não altera nada. |
| `pocket-relay upgrade [<versão>]` | Baixa a última estável (ou a versão pedida), confere SHA-256 e, com o `gh` logado, a atestação; ativa, reinicia e volta sozinho se o Relay não iniciar. |
| `pocket-relay rollback [<versão>]` | Volta para uma versão instalada (padrão: a anterior). |
| `pocket-relay uninstall [--purge]` | Remove serviço ou container, links, hooks do Pocket Relay e as versões. Configuração, banco e log só saem com `--purge`; as conversas em `~/.claude` ficam. |
| `pocket-relay setup` | Roda o assistente de novo (reconfigurar, trocar de modo). |

`upgrade`, `rollback` e `uninstall` pedem confirmação; `--yes` confirma direto. Versões
anteriores à 0.3.0 (exceto a candidata `0.3.0-rc.1`) não têm o assistente: para elas, use a
instalação manual abaixo.

### Sem perguntas (automação)

`setup --answers <arquivo>` lê as respostas de um arquivo `POCKETRELAY_<CHAVE>=valor`; o que
faltar fica no padrão da pergunta. Secrets nunca vão no arquivo: a URL do Workflow vem de um
arquivo `chmod 600` indicado por `POCKETRELAY_WORKFLOW_URL_FILE`.

```bash
POCKETRELAY_MODE=service                     # ou container
POCKETRELAY_WORKFLOW_URL_FILE=/caminho/privado/workflow.url
POCKETRELAY_OBJECT_ID=<object-id-entra>
POCKETRELAY_TENANT_ID=<tenant-id-entra>
POCKETRELAY_AGENT_CLAUDE=true
POCKETRELAY_AGENT_TERMINAL=false             # modo ausente (hooks)
POCKETRELAY_AGENT_COPILOT=false
POCKETRELAY_PROJECTS_DIR=/home/<usuario>/projetos
POCKETRELAY_PROBE_TEAMS=false                # cartão de teste exige alguém para responder
POCKETRELAY_START=true
```

Outras chaves: `RECONFIGURE`, `KEEP_WORKFLOW_URL`, `BEARER_TOKEN_FILE`, `INFO_BRANCH`,
`COMPOSER`, `PROXY`, `PROBE_CLAUDE`, `PROBE_FOLDER`, `CLAUDE_HOOKS` e `ACTIVATE` (todas com o
prefixo `POCKETRELAY_`).

## Instalação manual

Os mesmos passos, um a um, para quem prefere não usar o assistente ou instala uma versão
anterior à 0.3.0.

## 1. Criar o canal

Configure o Workflow do Teams seguindo [canais/teams.md](canais/teams.md#1-criar-o-workflow).
Ao final você terá a URL do gatilho, o hostname aprovado e os IDs Entra do respondente.

## 2. Baixar e conferir a release

Cada release traz `pocket-relay-<rid>.tar.gz` para `linux-x64` e `linux-arm64`, o SBOM SPDX
(`pocket-relay-<rid>.spdx.json`), o `SHA256SUMS` e a atestação de proveniência do GitHub. O
pacote contém:

| Arquivo | Uso |
| --- | --- |
| `Altivy.PocketRelay.Host` | O Relay |
| `pocket-relay-hook` | Cliente dos hooks do Claude Code ([modo ausente](agentes/claude-code.md#sessões-abertas-no-terminal-modo-ausente)) |
| `systemd/pocket-relay.service` | Unidade do serviço de usuário |
| `relay.env.example` | Todas as chaves de configuração, comentadas |
| `container/` | Definições para rodar em [container](container.md) |
| `LICENSE`, `THIRD-PARTY-NOTICES.md` | Licença MIT e avisos de terceiros |

```bash
V=$(gh release view -R altivy-it/PocketRelay --json tagName --jq .tagName | sed 's/^v//')  # última estável
RID=linux-x64           # ou linux-arm64 (uname -m: x86_64 ou aarch64)
install -d -m 700 ~/.local/lib/pocketrelay ~/.local/share/pocketrelay ~/.local/state/pocketrelay
D=$(mktemp -d) && cd "$D"
gh release download "v$V" -R altivy-it/PocketRelay -p "pocket-relay-$RID.tar.gz" -p SHA256SUMS
sha256sum --check --ignore-missing SHA256SUMS                       # deve mostrar "OK"
gh attestation verify "pocket-relay-$RID.tar.gz" -R altivy-it/PocketRelay   # proveniência do GitHub
install -d -m 700 ~/.local/lib/pocketrelay/$V
tar -xzf "pocket-relay-$RID.tar.gz" -C ~/.local/lib/pocketrelay/$V
ln -sfn "$V" ~/.local/lib/pocketrelay/current
cd ~ && rm -r "$D"
```

Sem `gh` no servidor, baixe os arquivos pela página da release, confira com
`sha256sum --check` e copie para o servidor.

## 3. Configurar

Nenhum secret vai para a linha de comando, para variáveis de ambiente ou para o `relay.env`:
todos ficam em arquivos `chmod 600`.

```bash
install -d -m 700 ~/.config/relay
head -c 32 /dev/urandom | base64 > ~/.config/relay/correlation.key   # chave HMAC
${EDITOR:-nano} ~/.config/relay/workflow.url                          # cole a URL do gatilho
cp ~/.local/lib/pocketrelay/current/relay.env.example ~/.config/relay/relay.env
${EDITOR:-nano} ~/.config/relay/relay.env                             # hostname, IDs Entra, agentes
chmod 600 ~/.config/relay/*
```

O `relay.env.example` traz todas as chaves com comentários; a referência completa está em
[configuracao.md](configuracao.md). O mínimo para sessões do Claude Code: `DryRun`,
`CorrelationKeyFile`, `Workflow:*` (URL, host, `AuthMode`, `InfoBranch=true`,
`Composer=true`), `Responder:*` e o agente `claude-code`.

Por padrão, `/nova` aceita pastas dentro do HOME; para restringir, defina
`RELAY_Relay__Sessions__AllowedRoots__0`. Se usar proxy, crie `~/.config/relay/proxy.env`
(`HTTPS_PROXY=...`, `NO_PROXY=...`, `chmod 600`).

## 4. Conferir o agente

Antes de ligar o canal, prove que o agente funciona (custa um turno do modelo; o pedido de
permissão é recusado e nada é gravado):

```bash
~/.local/lib/pocketrelay/current/Altivy.PocketRelay.Host --probe-claude ~/projetos/<pasta-de-teste> \
  --env-file ~/.config/relay/relay.env
```

A saída mostra o pedido de permissão, `⛔ Recusado`, a resposta do agente e o comando
`cl -d ... -r <id>` para continuar no terminal.

## 5. Instalar e iniciar o serviço

```bash
install -d -m 700 ~/.config/systemd/user
install -m 600 ~/.local/lib/pocketrelay/current/systemd/pocket-relay.service ~/.config/systemd/user/
systemctl --user daemon-reload
systemctl --user enable --now pocket-relay.service
systemctl --user status pocket-relay.service
tail -f ~/.local/state/pocketrelay/relay.log      # "Relay iniciado (DryRun=False, agentes: claude, ...)"
```

Em segundos o cartão de composição aparece no chat do Teams. Envie `/ajuda`.

A unidade usa `%h` (o seu HOME) e não precisa ser editada. Para o serviço subir no boot,
sem você estar logado, habilite o linger: `loginctl enable-linger "$USER"`. Na maioria das
distribuições o próprio usuário pode fazer isso; se o sistema pedir senha de
administrador, é o único passo que depende dele (sem linger, o serviço roda enquanto você
tiver uma sessão aberta).

## Atualizar, voltar versão e remover

```bash
# Atualizar: baixe e confira a nova versão como no passo 2 (nova pasta $V) e reinicie
ln -sfn "$V" ~/.local/lib/pocketrelay/current && systemctl --user restart pocket-relay.service

# Voltar para a versão anterior
ls ~/.local/lib/pocketrelay        # escolha a pasta
ln -sfn <versão-anterior> ~/.local/lib/pocketrelay/current && systemctl --user restart pocket-relay.service

# Remover (mantém configuração, banco e log; apague-os à mão se quiser)
systemctl --user disable --now pocket-relay.service
rm ~/.config/systemd/user/pocket-relay.service && systemctl --user daemon-reload
rm -r ~/.local/lib/pocketrelay
```

Versões antigas ficam em `~/.local/lib/pocketrelay/` até você removê-las. Operação do dia a
dia, backup e diagnóstico estão em [operacao.md](operacao.md).

<details>
<summary>Compilar a partir do código (sem release)</summary>

Para desenvolvimento ou para testar um commit que ainda não virou release. O SDK .NET 10 só
é necessário para compilar; instale-o no escopo do usuário (`~/.dotnet`, sem sudo) com o
script oficial:

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 10.0 --install-dir ~/.dotnet && rm /tmp/dotnet-install.sh
export PATH="$HOME/.dotnet:$PATH"
```

Publique de dentro do clone, com caminho relativo (se `~/projetos` for um link simbólico,
o caminho absoluto pelo link quebra as referências entre projetos). Esta forma gera a aplicação
self-contained (JIT); o pacote AOT igual ao da release sai de
`tools/scripts/ci/Publish-NativeAot.ps1` ([desenvolvimento](desenvolvimento.md)).

```bash
cd ~/projetos/PocketRelay
V=$(git rev-parse --short=12 HEAD)
dotnet publish src/Altivy.PocketRelay.Host/Altivy.PocketRelay.Host.csproj \
  -c Release -r linux-x64 --self-contained -o ~/.local/lib/pocketrelay/$V
ln -sfn "$V" ~/.local/lib/pocketrelay/current
```

A unidade systemd fica em `deploy/systemd/pocket-relay.service` e o exemplo de configuração em
`relay.env.example`, na raiz do clone.

</details>
