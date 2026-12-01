# Instalação com container

Para servidores onde **não é permitido instalar um programa novo**, mas Podman ou Docker
estão disponíveis. A imagem é montada no próprio servidor a partir do pacote da
[release](https://github.com/altivy-it/PocketRelay/releases) e contém **somente o Relay**
(executável Native AOT, sem .NET). Todo o resto continua no host e entra no container por
bind mount:

- a **pasta de projetos**, no mesmo caminho do host (o agente lê e grava ali);
- o **Claude Code do host**: o binário e o `~/.claude` (credenciais e conversas,
  compartilhados com o terminal);
- a **rede do host** (somente saída; o Agent Host do VS Code exige loopback);
- a configuração e os secrets, somente leitura.

Fora isso, o container roda com o seu UID/GID, filesystem somente leitura, `cap_drop: ALL`,
`no-new-privileges` e sem relabel SELinux das pastas do usuário.

> **Atalho:** o assistente da [instalação guiada](instalacao.md#instalação-guiada-recomendado),
> no modo `container`, grava o `container.env`, mostra a função `relay-compose` e sobe o
> container. Os passos abaixo são o mesmo processo, feito à mão.

## Requisitos

- Linux x64 ou arm64 com **Podman 4+** (rootless, recomendado) ou **Docker 24+**, com `compose`.
- **Claude Code instalado no host** (instalação nativa, binário único) e autenticado pelo
  usuário. O container usa esse binário e essas credenciais; o contrato stream-json foi
  validado com a versão **2.1.332**.
- Um **canal de mensagens** configurado: hoje o [Microsoft Teams](canais/teams.md).

## 1. Criar o canal

Configure o Workflow do Teams seguindo [canais/teams.md](canais/teams.md#1-criar-o-workflow).

## 2. Baixar e conferir a release

O pacote é o mesmo da [instalação pela release](instalacao.md#2-baixar-e-conferir-a-release):
siga o passo 2 de lá (download, `sha256sum --check`, `gh attestation verify` e extração em
`~/.local/lib/pocketrelay/<versão>` com o link `current`). No modo container, o executável
não roda no host: a pasta extraída é só o contexto do build da imagem, com as definições em
`container/`.

## 3. Configurar

A configuração do Relay é a mesma da instalação nativa
([passo 3](instalacao.md#3-configurar)): `~/.config/relay` com `correlation.key`,
`workflow.url` e `relay.env`. Em seguida, informe ao compose os caminhos do host, num arquivo
fora da pasta da versão (assim ele sobrevive às atualizações):

```bash
cat > ~/.config/relay/container.env <<EOF
RELAY_UID=$(id -u)
RELAY_GID=$(id -g)
RELAY_CONFIG_DIR=$HOME/.config/relay
RELAY_DATA_DIR=$HOME/.local/share/pocketrelay
RELAY_PROJECTS_DIR=$(readlink -f ~/projetos)
RELAY_CLAUDE_DIR=$HOME/.claude
RELAY_CLAUDE_BIN=$(readlink -f "$(command -v claude)")
RELAY_IMAGE_TAG=$(readlink ~/.local/lib/pocketrelay/current)
EOF
install -d -m 700 ~/.local/share/pocketrelay/home
chmod 600 ~/.config/relay/container.env
```

O exemplo comentado está em `container/container.env.example` no pacote.
`RELAY_PROJECTS_DIR` deve ser o **caminho real** (sem links): é por ele que o Claude Code
identifica a conversa, e o terminal precisa enxergar o mesmo caminho. Se usar proxy,
acrescente `HTTPS_PROXY`, `HTTP_PROXY` e `NO_PROXY`.

| Variável | Descrição |
| --- | --- |
| `RELAY_UID` / `RELAY_GID` | Seu `id -u` / `id -g`: dono dos secrets, dos projetos e de `~/.claude`. |
| `RELAY_CONFIG_DIR` | Pasta do `relay.env` e dos secrets. |
| `RELAY_DATA_DIR` | Dados persistentes (banco e HOME do container). |
| `RELAY_PROJECTS_DIR` | Pasta de projetos pelo caminho real. |
| `RELAY_CLAUDE_DIR` / `RELAY_CLAUDE_BIN` | `~/.claude` e o binário nativo do Claude Code. |
| `RELAY_IMAGE_TAG` | Tag da imagem local (a versão instalada). |
| `HTTPS_PROXY` / `HTTP_PROXY` / `NO_PROXY` | Proxy de saída, se houver. |
| `RELAY_BASE_IMAGE` | Imagem base (padrão `mcr.microsoft.com/dotnet/runtime-deps:10.0`); veja [ferramentas do agente](#ferramentas-do-agente). |

## 4. Comando do compose

Os comandos do compose rodam da pasta da versão instalada, com o `container.env`. Crie uma
função no seu `~/.bashrc` (ou `~/.zshrc`):

```bash
# Podman rootless (keep-id mantém seu UID dentro do container)
relay-compose() { (cd ~/.local/lib/pocketrelay/current && podman compose --env-file ~/.config/relay/container.env -f container/compose.yaml -f container/compose.podman.yaml "$@"); }

# Docker
relay-compose() { (cd ~/.local/lib/pocketrelay/current && docker compose --env-file ~/.config/relay/container.env -f container/compose.yaml "$@"); }
```

## 5. Conferir o agente dentro do container

Antes de ligar o Teams, prove que o agente funciona no container (custa um turno do
modelo; o pedido de permissão é recusado, nada é gravado):

```bash
relay-compose build
relay-compose run --rm relay --probe-claude "$(readlink -f ~/projetos)/<uma-pasta-de-teste>"
```

## 6. Subir o Relay

```bash
relay-compose up -d --build
```

Em segundos o cartão de composição aparece no chat do Teams. Envie `/ajuda`.

## 7. Iniciar junto com o servidor

- **Podman rootless:** habilite o reinício de containers do usuário e o linger, para subir
  sem login: `systemctl --user enable --now podman-restart.service` e
  `loginctl enable-linger "$USER"`.
- **Docker:** o `restart: unless-stopped` do compose basta.

## O que o container monta

| Host | Container | Uso |
| --- | --- | --- |
| `RELAY_CONFIG_DIR` | mesmo caminho, somente leitura | `relay.env` (`env_file`) e arquivos secretos |
| `RELAY_DATA_DIR` | `/var/lib/pocketrelay` | banco SQLite e HOME do container |
| `RELAY_PROJECTS_DIR` | mesmo caminho | pastas das sessões (o agente lê e grava aqui) |
| `RELAY_CLAUDE_DIR` | mesmo caminho (`CLAUDE_CONFIG_DIR`) | credenciais e conversas, compartilhadas com o terminal |
| `RELAY_CLAUDE_BIN` | `/usr/local/bin/claude`, somente leitura | CLI do Claude Code do host (sem autoatualização) |

## Operação

```bash
relay-compose logs -f relay            # acompanhar (Podman: veja a nota abaixo)
relay-compose restart relay            # depois de editar o relay.env
relay-compose down                     # parar
relay-compose run --rm relay --novo-cartao   # diagnósticos: qualquer modo de operacao.md
```

Em Podman rootless com driver `journald`, `podman logs` pode vir vazio; use
`--log-driver k8s-file` ou leia o journal com permissão. Backup, reinício e diagnóstico estão em
[operacao.md](operacao.md).

**Atualizar:** baixe e confira a nova versão (passo 2), aponte `current` para ela, ajuste
`RELAY_IMAGE_TAG` no `container.env` e recrie o container:

```bash
ln -sfn "$V" ~/.local/lib/pocketrelay/current
sed -i "s/^RELAY_IMAGE_TAG=.*/RELAY_IMAGE_TAG=$V/" ~/.config/relay/container.env
relay-compose up -d --build
```

Para voltar de versão, aponte `current` e `RELAY_IMAGE_TAG` para a anterior e repita o
`up -d --build`.

## Sessões abertas no terminal

Para o [modo ausente](agentes/claude-code.md#sessões-abertas-no-terminal-modo-ausente), o
cliente `pocket-relay-hook` roda no host e fala com o Relay por um socket Unix. Monte a pasta do
socket com o override `container/compose.hooks.yaml`:

```bash
install -d -m 700 "$XDG_RUNTIME_DIR/pocketrelay"
echo "RELAY_HOOKS_DIR=$XDG_RUNTIME_DIR/pocketrelay" >> ~/.config/relay/container.env
```

e acrescente `-f container/compose.hooks.yaml` à função `relay-compose`. O cliente vem no mesmo
pacote (`~/.local/lib/pocketrelay/current/pocket-relay-hook`) e não precisa de instalação: é
apontado no `~/.claude/settings.json`.

## Ferramentas do agente

As ferramentas do Claude Code (Bash, edição de arquivos) rodam **dentro do container**: o Bash
só encontra o que existe na imagem. A base padrão (`runtime-deps`) traz o mínimo (`bash`,
coreutils, certificados), sem `git`, `curl` ou SDKs. Para o agente usar outras ferramentas,
aponte `RELAY_BASE_IMAGE` para uma imagem própria da sua empresa com elas (glibc, mesma
arquitetura do pacote) e rode `relay-compose up -d --build`. Se o agente precisa de tudo o que
existe no host, prefira a [instalação pela release](instalacao.md).
