# Altivy Pocket Relay

**O "Remote Control" dos seus agentes de IA, na sua infraestrutura e no seu app de
mensagens.** O Pocket Relay roda no seu servidor de desenvolvimento e liga agentes como o
Claude Code e o Agent Host do VS Code ao Microsoft Teams. Pelo celular você abre uma
sessão numa pasta do servidor, conversa com o agente, aprova ou recusa cada ferramenta e,
quando quiser, passa a mesma conversa para o terminal e depois a traz de volta. O tráfego
não passa pela infraestrutura do fornecedor do agente: o Relay só faz conexões de saída
para o Teams Workflow e para a API do próprio agente.

> Repositório `altivy-it/PocketRelay`, solução `Altivy.PocketRelay.sln` (.NET 10). Na
> configuração (`Relay:*`, `RELAY_*`) o nome curto é **Relay**.

## Sumário

- [O que ele faz](#o-que-ele-faz)
- [Como funciona](#como-funciona)
- [Requisitos](#requisitos)
- [Instalação com container](#instalação-com-container)
- [Serviço nativo (sem container)](#serviço-nativo-sem-container)
- [Uso pelo Teams](#uso-pelo-teams)
- [Sessões abertas no terminal (modo ausente)](#sessões-abertas-no-terminal-modo-ausente)
- [Aliases do terminal](#aliases-do-terminal)
- [Configuração](#configuração)
- [Operação](#operação)
- [Diagnóstico](#diagnóstico)
- [Segurança](#segurança)
- [Limitações conhecidas](#limitações-conhecidas)
- [Desenvolvimento](#desenvolvimento)
- [Documentação](#documentação)

## O que ele faz

| Recurso | Situação |
| --- | --- |
| **Sessões remotas do Claude Code**: `/nova <pasta>`, conversa livre, resposta completa no Teams | Pronto e homologado (R-1 a R-8) |
| **Aprovação de ferramentas** pelo Teams: cartão com o comando ou o arquivo completo, Aprovar/Recusar, recusa automática sem resposta no prazo | Pronto |
| **Passagem para o terminal e volta**: `/terminal` devolve `cl -d <pasta> -r <id>`; `/retomar` traz a conversa de volta com o histórico | Pronto |
| **Sessão continua com sua máquina desligada**; reinício do Relay retoma sessões e o cartão aberto | Pronto |
| **Agent Host do VS Code** (AHP): perguntas e aprovações de um chat existente do VS Code | Pronto |
| **Sessões abertas no terminal** (`cl`, `claude --bg`): com `/ausente`, avisos e aprovações chegam ao Teams pelos hooks do Claude Code | Pronto (falta homologar no Teams real) |
| **Sessões remotas do Copilot CLI** (agente `acp`, `copilot --acp`): `/nova <pasta> copilot`, conversa, aprovações, `/terminal` com `copilot --resume` | Pronto (falta homologar no Teams real) |
| Codex | Planejado ([plano 031](docs/specs/031-sessao-remota/plan.md)) |
| Slack, Telegram, WhatsApp | Planejado; hoje somente Teams |

No Teams, cada sessão aparece como cartões no chat com o bot do **Fluxos de trabalho**:

- **cartão de composição** sempre por último no chat: campo de texto, **Enviar** e atalhos
  (**Sessões**, **Status**, **Parar**, **Terminal**, **Ajuda**);
- **cartão de permissão** quando o agente quer escrever um arquivo ou rodar um comando, com
  o conteúdo completo (sem cortes ou mascaramento) e **Aprovar**/**Recusar**;
- **avisos**: decisão tomada (✅ Aprovado / ⛔ Recusado / ⏱️ expirado), resultado de cada
  ferramenta e a resposta do agente com duração e custo do turno no rodapé.

## Como funciona

```text
 Celular / Teams                    Servidor (container do Relay)                Agente
┌───────────────┐  webhook   ┌──────────────────────────────────────┐  stdin/stdout ┌───────────────┐
│ Chat com o    │◄───────────│ Canal Teams (Workflow, 202+Location) │  stream-json  │ claude -p     │
│ bot do Flow   │───────────►│ Roteador de comandos e sessões       │◄─────────────►│ (1 processo   │
│ (cartões)     │  resposta  │ Pedidos com HMAC de uso único        │               │  por sessão)  │
└───────────────┘ assíncrona │ SQLite: sessões, vínculos, cartão    │  WebSocket    ├───────────────┤
                             └──────────────────────────────────────┘◄─────────────►│ VS Code Agent │
                                                                        loopback    │ Host (AHP)    │
                                                                                    └───────────────┘
```

1. O Relay publica cartões por um **Teams Workflow** (gatilho de webhook) e acompanha a
   resposta assíncrona (`202` + `Location`). Não há bot, Graph, ingress nem porta aberta.
2. Uma mensagem no cartão de composição vira um comando (`/nova`, `/status`...) ou texto
   para o agente da sessão ativa.
3. Cada sessão do **Claude Code** é um processo `claude -p` em stream-json na pasta da
   sessão. Todo pedido de permissão vem ao Relay (`--permission-prompt-tool stdio`), vira um
   cartão com token de correlação HMAC-SHA256 de uso único e só é aprovado pelo respondente
   autorizado (object ID e tenant Entra). Sem resposta no prazo, é recusado.
4. As conversas ficam no `~/.claude` do host, o mesmo do terminal: por isso `/terminal` e
   `/retomar` continuam a mesma conversa.

Detalhes: [ADR-006](docs/adr/adr-006-sessao-remota-multicanal.md),
[plano 031](docs/specs/031-sessao-remota/plan.md) e
[explicação do worker](docs/worker-explanation.md).

## Requisitos

- Linux com **Podman 4+** (rootless, recomendado) ou **Docker 24+**, com `compose`.
- **Claude Code instalado no host** (instalação nativa, binário único) e autenticado pelo
  usuário (`~/.claude/.credentials.json`). O container usa esse binário e essas credenciais;
  o contrato stream-json foi validado com a versão **2.1.332**.
- **Microsoft Teams** com permissão para criar um Workflow (Power Automate) com o gatilho
  *When a Teams webhook request is received* e cartão que aguarda resposta.
- Seu **object ID** e **tenant ID** Entra (o único respondente aceito).
- Opcional: VS Code Agent Host em loopback no mesmo host, para a fonte `agent-host`.

## Instalação com container

Os passos abaixo usam `~/.config/relay` para a configuração e `~/projetos` para os
projetos; ajuste se preferir outras pastas. Nenhum secret vai para a linha de comando, para
variáveis de ambiente ou para o `.env`: todos ficam em arquivos `chmod 600`.

### 1. Criar o Workflow no Teams

Siga o [tutorial do Teams](docs/tutorial-teams-session.md), etapas **2 a 4.5**: gatilho de
webhook, cartão que aguarda resposta, retorno assíncrono, ramo informativo
(`relay.kind = info`) e cartão de composição. Ao final você terá a URL do gatilho e o
hostname aprovado.

### 2. Clonar e preparar a configuração

```bash
git clone https://github.com/altivy-it/PocketRelay.git ~/projetos/PocketRelay
cd ~/projetos/PocketRelay

install -d -m 700 ~/.config/relay
head -c 32 /dev/urandom | base64 > ~/.config/relay/correlation.key   # chave HMAC
${EDITOR:-nano} ~/.config/relay/workflow.url                          # cole a URL do gatilho
cp relay.env.example ~/.config/relay/relay.env
${EDITOR:-nano} ~/.config/relay/relay.env                             # hostname, IDs Entra, fontes
chmod 600 ~/.config/relay/*
```

O [relay.env.example](relay.env.example) traz todas as chaves com comentários. O mínimo
para sessões do Claude Code: `DryRun`, `CorrelationKeyFile`, `Workflow:*` (URL, host,
`AuthMode`, `InfoBranch=true`, `Composer=true`), `Responder:*` e a fonte `claude-code`.

### 3. Informar os caminhos ao compose

```bash
cp .env.example .env
cat > .env <<EOF
RELAY_UID=$(id -u)
RELAY_GID=$(id -g)
RELAY_CONFIG_DIR=$HOME/.config/relay
RELAY_DATA_DIR=$HOME/.local/share/pocketrelay
RELAY_PROJECTS_DIR=$(readlink -f ~/projetos)
RELAY_CLAUDE_DIR=$HOME/.claude
RELAY_CLAUDE_BIN=$(readlink -f "$(command -v claude)")
EOF
install -d -m 700 ~/.local/share/pocketrelay/home
chmod 600 .env
```

`RELAY_PROJECTS_DIR` deve ser o **caminho real** (sem links): é por ele que o Claude Code
identifica a conversa, e o terminal precisa enxergar o mesmo caminho. Se usar proxy,
acrescente `HTTPS_PROXY`, `HTTP_PROXY` e `NO_PROXY` ao `.env`.

### 4. Conferir o Claude Code dentro do container

Antes de ligar o Teams, prove que o agente funciona no container (custa um turno do
modelo; o pedido de permissão é recusado, nada é gravado):

```bash
podman compose -f compose.yaml -f compose.podman.yaml run --rm relay \
  --probe-claude "$(readlink -f ~/projetos)/<uma-pasta-de-teste>"
```

A saída mostra o pedido de permissão, `⛔ Recusado`, a resposta do agente e o comando
`cl -d ... -r <id>` para continuar no terminal.

### 5. Subir o Relay

```bash
# Podman rootless (keep-id mantém seu UID dentro do container)
podman compose -f compose.yaml -f compose.podman.yaml up -d --build

# Docker
docker compose up -d --build
```

Em segundos o cartão de composição aparece no chat do Teams. Envie `/ajuda`.

### 6. Iniciar junto com o servidor

- **Podman rootless:** habilite o reinício de containers do usuário e o linger, para subir
  sem login: `systemctl --user enable --now podman-restart.service` e
  `loginctl enable-linger "$USER"`.
- **Docker:** o `restart: unless-stopped` do compose basta.

### O que o container monta

| Host | Container | Uso |
| --- | --- | --- |
| `RELAY_CONFIG_DIR` | mesmo caminho, somente leitura | `relay.env` (`env_file`) e arquivos secretos |
| `RELAY_DATA_DIR` | `/var/lib/pocketrelay` | banco SQLite e HOME do container |
| `RELAY_PROJECTS_DIR` | mesmo caminho | pastas das sessões (o agente lê e grava aqui) |
| `RELAY_CLAUDE_DIR` | mesmo caminho (`CLAUDE_CONFIG_DIR`) | credenciais e conversas, compartilhadas com o terminal |
| `RELAY_CLAUDE_BIN` | `/usr/local/bin/claude`, somente leitura | CLI do Claude Code do host (sem autoatualização) |

O container roda com o seu UID/GID, rede do host (somente saída; o Agent Host exige
loopback), filesystem somente leitura, `cap_drop: ALL`, `no-new-privileges` e sem relabel
SELinux das pastas do usuário. A imagem base padrão é o SDK .NET (Debian, com `git`, `bash`
e `curl`), porque as ferramentas do agente rodam dentro do container; veja
[Limitações conhecidas](#limitações-conhecidas).

## Serviço nativo (sem container)

Alternativa ao container para um servidor onde o Claude Code já está instalado: o Relay
roda como **serviço de usuário do systemd**, sem sudo, e usa só as pastas padrão do usuário
(XDG). As ferramentas do agente rodam direto no host, com tudo o que está instalado nele.

| Pasta | Conteúdo |
| --- | --- |
| `~/.config/relay/` | `relay.env`, secrets e `proxy.env` opcional (`0700`/`0600`) |
| `~/.config/systemd/user/pocket-relay.service` | Unidade do serviço ([deploy/systemd](deploy/systemd/pocket-relay.service)) |
| `~/.local/lib/pocketrelay/<versão>/` e `current` | Aplicação (pacote Native AOT da release: não precisa de .NET instalado) |
| `~/.local/share/pocketrelay/pocketrelay.db` | Sessões, vínculos e cartão aberto |
| `~/.local/state/pocketrelay/relay.log` | Log do serviço |

### 1. Workflow e configuração

Faça as etapas [1](#1-criar-o-workflow-no-teams) e [2](#2-clonar-e-preparar-a-configuração)
da instalação com container (Workflow, `~/.config/relay`, `relay.env`). Por padrão, `/nova`
aceita pastas dentro do HOME; para restringir, defina `RELAY_Relay__Sessions__AllowedRoots__0`.
Se usar proxy, crie `~/.config/relay/proxy.env` (`HTTPS_PROXY=...`, `NO_PROXY=...`, `chmod 600`).

### 2. Instalar a aplicação

Cada [release](https://github.com/altivy-it/PocketRelay/releases) traz o pacote **Native AOT**
`pocket-relay-<rid>.tar.gz` para `linux-x64` e `linux-arm64`: executável nativo, sem .NET
instalado no servidor. O pacote contém `Altivy.PocketRelay.Host`, o cliente `pocket-relay-hook`,
`systemd/pocket-relay.service`, `relay.env.example`, `LICENSE` e `THIRD-PARTY-NOTICES.md`. Junto
vêm o SBOM SPDX (`pocket-relay-<rid>.spdx.json`) e o `SHA256SUMS`.

Baixe com o `gh` (`gh auth login`) ou pela página da release e copie para o servidor.

```bash
V=0.1.0                 # versão da release, sem o "v"
RID=linux-x64           # ou linux-arm64 (uname -m: x86_64 ou aarch64)
install -d -m 700 ~/.local/lib/pocketrelay ~/.local/share/pocketrelay ~/.local/state/pocketrelay
D=$(mktemp -d) && cd "$D"
gh release download "v$V" -R altivy-it/PocketRelay -p "pocket-relay-$RID.tar.gz" -p SHA256SUMS
sha256sum --check --ignore-missing SHA256SUMS     # deve mostrar "OK"
install -d -m 700 ~/.local/lib/pocketrelay/$V
tar -xzf "pocket-relay-$RID.tar.gz" -C ~/.local/lib/pocketrelay/$V
ln -sfn "$V" ~/.local/lib/pocketrelay/current
cd ~ && rm -r "$D"
```

<details>
<summary>Compilar a partir do código (sem release)</summary>

O SDK .NET 10 só é necessário para compilar. Sem ele, instale no escopo do usuário
(`~/.dotnet`, sem sudo) com o script oficial, ou compile num container descartável:

```bash
# Opção A: SDK do usuário
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 10.0 --install-dir ~/.dotnet && rm /tmp/dotnet-install.sh
export PATH="$HOME/.dotnet:$PATH"

# Opção B: sem SDK no host; use o comando "podman run" do próximo bloco no lugar do "dotnet publish"
```

Publique de dentro do clone, com caminho relativo (se `~/projetos` for um link simbólico,
o caminho absoluto pelo link quebra as referências entre projetos). Esta forma gera a aplicação
self-contained (JIT); o pacote AOT igual ao da release sai de
`tools/scripts/ci/Publish-NativeAot.ps1` (ver [CI/CD](.github/CI-CD.md)).

```bash
cd ~/projetos/PocketRelay
V=$(git rev-parse --short=12 HEAD)
install -d -m 700 ~/.local/lib/pocketrelay ~/.local/share/pocketrelay ~/.local/state/pocketrelay
dotnet publish src/Altivy.PocketRelay.Host/Altivy.PocketRelay.Host.csproj \
  -c Release -r linux-x64 --self-contained -o ~/.local/lib/pocketrelay/$V
# Opção B (Podman rootless, os arquivos ficam com o seu usuário):
#   podman run --rm --security-opt label=disable -e HTTPS_PROXY -e NO_PROXY \
#     -v "$PWD:/src" -v "$HOME/.local/lib/pocketrelay:/out" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
#     dotnet publish src/Altivy.PocketRelay.Host/Altivy.PocketRelay.Host.csproj \
#     -c Release -r linux-x64 --self-contained -o /out/$V
ln -sfn "$V" ~/.local/lib/pocketrelay/current
```

</details>

Confira o agente antes do Teams (custa um turno; a permissão é recusada):

```bash
~/.local/lib/pocketrelay/current/Altivy.PocketRelay.Host --probe-claude ~/projetos/<pasta-de-teste>
```

### 3. Instalar e iniciar o serviço

```bash
install -d -m 700 ~/.config/systemd/user
# Do pacote da release (ou deploy/systemd/pocket-relay.service, se compilou do código)
install -m 600 ~/.local/lib/pocketrelay/current/systemd/pocket-relay.service ~/.config/systemd/user/
systemctl --user daemon-reload
systemctl --user enable --now pocket-relay.service
systemctl --user status pocket-relay.service
tail -f ~/.local/state/pocketrelay/relay.log      # "Relay iniciado (DryRun=False, fontes: claude)"
```

A unidade usa `%h` (o seu HOME) e não precisa ser editada. Para o serviço subir no boot,
sem você estar logado, habilite o linger: `loginctl enable-linger "$USER"`. Na maioria das
distribuições o próprio usuário pode fazer isso; se o sistema pedir senha de
administrador, é o único passo que depende dele (sem linger, o serviço roda enquanto você
tiver uma sessão aberta).

### Atualizar, voltar versão e remover

```bash
# Atualizar: instale a nova versão como no passo 2 (nova pasta $V) e reinicie
ln -sfn "$V" ~/.local/lib/pocketrelay/current && systemctl --user restart pocket-relay.service
# Compilando do código: git pull, dotnet publish para a pasta do novo commit e o mesmo ln/restart

# Voltar para a versão anterior
ls ~/.local/lib/pocketrelay        # escolha a pasta
ln -sfn <versão-anterior> ~/.local/lib/pocketrelay/current && systemctl --user restart pocket-relay.service

# Remover (mantém configuração, banco e log; apague-os à mão se quiser)
systemctl --user disable --now pocket-relay.service
rm ~/.config/systemd/user/pocket-relay.service && systemctl --user daemon-reload
rm -r ~/.local/lib/pocketrelay
```

Versões antigas ficam em `~/.local/lib/pocketrelay/` até você removê-las. Em hosts
gerenciados pela role Ansible `copilot_host`, a tag `pocket-relay` faz estes passos
automaticamente.

## Uso pelo Teams

### Comandos

Digite no cartão de composição e clique **Enviar** (ou use os atalhos):

| Comando | O que faz |
| --- | --- |
| `/nova <pasta> [agente]` | Cria uma sessão na pasta (relativa à pasta de projetos) e a torna ativa |
| `/sessoes` | Lista as sessões (`*` = ativa nesta conversa) |
| `/usar <id>` | Escolhe a sessão ativa |
| `/status` | Mostra a sessão ativa (agente, pasta, estado) |
| `/parar` | Interrompe o turno em andamento; a sessão continua |
| `/terminal` | Libera a sessão para o terminal e devolve o comando `cl` |
| `/retomar [id]` | Traz a sessão de volta do terminal (ou de um encerramento) |
| `/encerrar` | Encerra o processo da sessão; a conversa pode ser retomada |
| `/ausente` | Liga o modo ausente: avisos e aprovações das sessões abertas no terminal chegam ao Teams ([detalhes](#sessões-abertas-no-terminal-modo-ausente)) |
| `/presente` | Desliga o modo ausente: as sessões do terminal voltam a ser tratadas só no terminal |
| `/parear <código>` | Autoriza a sua identidade com o código gerado no host por `--pair` ([detalhes](#identidades-e-pareamento)) |
| `/identidades` | Lista as identidades autorizadas (configuradas e pareadas) |
| `/esquecer <id>` | Remove uma identidade pareada (id curto de `/identidades`) |
| `/novo-cartao` | Publica um cartão de composição novo no fim da conversa (útil quando o atual ficou lá em cima); o anterior deixa de valer |
| `/ajuda` | Mostra a ajuda |

Qualquer outro texto vai para o agente da sessão ativa. Para enviar um texto que começa
com `/`, use `//`. Os ids aceitam o prefixo curto de 8 caracteres.

### Um dia de uso

1. `/nova api`: o Relay responde `Sessão a68281fc criada com claude em .../projetos/api`.
2. Escreva a tarefa: `Rode os testes e corrija o que falhar.`
3. Para cada escrita ou comando que não seja só leitura chega um cartão de permissão.
   **Aprovar** executa uma vez; **Recusar** não executa e o agente é avisado. Comandos só
   de leitura (ex.: `ls`, `cat`) o Claude Code aprova sozinho.
4. A resposta chega com `Turno concluído · 42 s · US$ 0.15` no rodapé, e um novo cartão
   de composição aparece no fim do chat.
5. Chegou ao computador? Passe a conversa para o terminal (próxima seção) e continue de
   onde parou; depois traga de volta com `/retomar`.

### Passar a sessão para o terminal e voltar

São dois lugares diferentes: os comandos com `/` do Pocket Relay vão no **Teams**; o
comando `cl` vai no **terminal do seu computador**.

**1. No Teams, libere a sessão.** No cartão de composição "Pocket Relay" (no fim do chat
do Fluxos de trabalho), digite `/terminal` e clique **Enviar**, ou clique no atalho
**Terminal**. O Relay encerra o processo do Claude que atendia o Teams e responde:

```text
Sessão 3f2a91c0 liberada para o terminal. No terminal:
cl -d /srv/projetos/minha-api -r 0f1e2d3c-4b5a-4c6d-8e7f-90a1b2c3d4e5
Para trazer de volta: /retomar 3f2a91c0
```

**2. No terminal do seu computador, continue a conversa.** Copie a linha `cl -d … -r …` do
aviso e cole num terminal, como qualquer comando:

```bash
cl -d /srv/projetos/minha-api -r 0f1e2d3c-4b5a-4c6d-8e7f-90a1b2c3d4e5
```

O `cl` é um alias da sua máquina (veja [Aliases do terminal](#aliases-do-terminal)): abre
um `ssh` para o servidor do Relay, cria uma sessão `tmux` na pasta do projeto e inicia
`claude --resume <id>`. O Claude Code abre com toda a conversa feita pelo Teams, e você
continua dali (revisar o diff, pedir ajustes, fazer commit). Como roda em `tmux`, a sessão
sobrevive a uma queda do `ssh`. Sem o alias, faça o mesmo à mão:

```bash
ssh <servidor>
cd /srv/projetos/minha-api
claude --resume 0f1e2d3c-4b5a-4c6d-8e7f-90a1b2c3d4e5
```

**3. Volte para o celular.** No terminal, saia do Claude Code com `/exit` (esse `/exit` é
do Claude Code, digitado no terminal). Depois, no Teams, envie `/retomar 3f2a91c0` no
cartão de composição: a conversa volta com o que você fez no terminal.

| Comando | Onde digitar |
| --- | --- |
| `/nova`, `/terminal`, `/retomar`, `/status`, `/parar`… | Teams, no cartão de composição |
| `cl -d <pasta> -r <id>` (ou `ssh` + `claude --resume <id>`) | Terminal do seu computador |
| `/exit` | Terminal, dentro do Claude Code |

Uma sessão tem um dono por vez: enquanto estiver com o terminal, mensagens pelo Teams são
recusadas com a orientação de usar `/retomar`. Não rode `/retomar` com o Claude ainda
aberto no terminal: os dois escreveriam na mesma conversa ao mesmo tempo.

## Sessões abertas no terminal (modo ausente)

As sessões que você abre direto no terminal (`cl -d api`, `claude`, `claude --bg`) não são do
Relay, mas podem avisar e pedir aprovação pelo Teams quando você sair de perto. Elas falam com
o Relay pelos **hooks do Claude Code**, através do cliente `pocket-relay-hook` e de um socket
Unix privado (`$XDG_RUNTIME_DIR/pocketrelay/hooks.sock`, pasta `0700`, socket `0600`, só o seu
usuário).

| Modo | O que acontece |
| --- | --- |
| **Presente** (padrão) | Nada muda: pedidos de permissão aparecem só no terminal. |
| **Ausente** (`/ausente`) | Cada pedido de permissão vira um cartão **Aprovar/Recusar** no Teams; fim de turno e "aguardando você" viram avisos. |

- O modo vale para todas as sessões do terminal e sobrevive a reinícios; `/status` mostra o
  modo atual, e o cartão de composição avisa quando ele está ligado.
- **Nunca aprova sozinho:** sem resposta no Teams dentro de `RequestTimeToLive`, o Relay
  parado ou o socket ausente, o hook não decide nada e o pedido continua no terminal.
- A conversa livre com uma sessão do terminal continua exigindo `/retomar` (o Claude Code não
  aceita mensagens de fora numa sessão aberta; decisão D6 do plano). As sessões que o próprio
  Relay cria não carregam os hooks do usuário, então não há aviso em dobro.
- Pedidos que o Claude Code já aprova sozinho (comandos só de leitura, modo `auto`) não geram
  cartão.

**1. Ligar a fonte no `relay.env`** e reiniciar o Relay:

```bash
RELAY_Relay__Agents__1__Name=terminal
RELAY_Relay__Agents__1__Type=claude-hooks
```

**2. Instalar o cliente** (Native AOT: executável nativo de ~2,5 MB que inicia em milissegundos).
Ele já vem no pacote da release, ao lado do Relay:

```bash
ln -sfn ../lib/pocketrelay/current/pocket-relay-hook ~/.local/bin/pocket-relay-hook
```

Compilando do código (exige `clang` ou `gcc` e `zlib`; sem eles, acrescente
`-p:PublishAot=false --self-contained`):

```bash
cd ~/projetos/PocketRelay
dotnet publish src/Altivy.PocketRelay.Hook/Altivy.PocketRelay.Hook.csproj -c Release -r linux-x64 \
  -o ~/.local/lib/pocketrelay/hook
ln -sfn ../lib/pocketrelay/hook/pocket-relay-hook ~/.local/bin/pocket-relay-hook
```

**3. Registrar os hooks** no `~/.claude/settings.json` (junte à chave `hooks` existente, sem
apagar outros hooks). O `timeout` do `PermissionRequest` precisa ser maior que
`RequestTimeToLive` (15 min por padrão):

```json
{
  "hooks": {
    "PermissionRequest": [{ "hooks": [{ "type": "command", "command": "\"$HOME/.local/bin/pocket-relay-hook\"", "timeout": 960 }] }],
    "Notification": [{ "hooks": [{ "type": "command", "command": "\"$HOME/.local/bin/pocket-relay-hook\"", "timeout": 10 }] }],
    "Stop": [{ "hooks": [{ "type": "command", "command": "\"$HOME/.local/bin/pocket-relay-hook\"", "timeout": 10 }] }]
  }
}
```

**4. Usar:** antes de sair, envie `/ausente` no Teams; ao voltar, `/presente`.

No container, monte a pasta do socket com o override [compose.hooks.yaml](compose.hooks.yaml)
(`RELAY_HOOKS_DIR=$XDG_RUNTIME_DIR/pocketrelay` no `.env`, pasta criada com `install -d -m 700`)
e acrescente `-f compose.hooks.yaml` aos comandos do compose; o cliente roda no host.

## Aliases do terminal

Os aliases ligam o terminal da sua máquina ao servidor do Relay: abrem o Claude Code numa
sessão `tmux` persistente no servidor, por `ssh`, e são o que o `/terminal` devolve. São
criados pela role Ansible `copilot_host` do repositório de ambiente de desenvolvimento
(`workstation-ansible`), tag `claude-remote`:

```bash
bash scripts/bash/run-ansible.sh --inventory <inventario> --limit <servidor> \
  --playbook ansible/playbooks/configure-copilot-host.yml \
  --ansible-config ansible/ansible.cfg --tags claude-remote --apply
```

| Onde | O que é instalado |
| --- | --- |
| Sua máquina | `~/.local/bin/claude-lab` e o bloco `ANSIBLE CLAUDE LAB` no `~/.zshrc`/`~/.bashrc` com os aliases `cl`, `clc` e `clr` |
| Servidor | `~/.local/bin/claude-tmux` (e `tmux`, se faltar) e os mesmos aliases no `~/.bashrc`/`~/.zshrc`, chamando `claude-tmux` direto |

Abra um terminal novo para carregar os aliases. Na sua máquina, `cl` = `claude-lab`
(`ssh -t <servidor> claude-tmux ...`); no servidor, `cl` = `claude-tmux`. As opções são as
mesmas:

| Comando | O que faz |
| --- | --- |
| `cl` | Abre ou reconecta a sessão `claude-projetos` em `~/projetos` do servidor |
| `cl -d api` | Sessão `claude-api` em `~/projetos/api` (pasta relativa parte de `~/projetos`) |
| `cl -n meu-projeto` | **Projeto novo:** cria `~/projetos/meu-projeto` no servidor, se não existir, e abre o Claude nela |
| `clc -d api` | Inicia com `claude --continue`: a última conversa da pasta |
| `clr -d api` | Inicia com `claude --resume`: escolher a conversa da pasta |
| `cl -d api -r <id>` | Retoma uma conversa específica (o comando que o `/terminal` devolve) |
| `cl -s api-2 -d api` | Segunda sessão `tmux` em paralelo na mesma pasta |
| `cl -l` | Lista as sessões `tmux` do servidor |
| `cl --dry-run -n x` | Mostra o que faria (`ssh`, `mkdir`, `tmux`) sem executar |
| `cl -d api -- --model sonnet` | Depois de `--`, os argumentos vão direto para o `claude` |

- **Sair sem encerrar:** `Ctrl+b` e depois `d`. O Claude continua no servidor, e a sua
  máquina pode ser desligada; `cl -d api` reconecta à mesma sessão.
- **Sessão já aberta:** se a sessão `tmux` já existe, `cl` só reconecta e avisa que
  ignorou `-c`/`-r`; para retomar outra conversa, saia do Claude ou use `-s`.
- **`cl -n`** só cria pastas dentro de `~/projetos` (sem `..`, caminho absoluto fora dela
  ou `~` fora dela); se a pasta já existe, apenas abre. A pasta é criada vazia: peça ao
  Claude o `git init` ou o esqueleto do projeto, ou clone antes com
  `ssh <servidor> 'git clone <url> ~/projetos/<pasta>'`.
- Não crie a pasta do projeto na sua máquina local: o projeto existe só no servidor.

Sem o Ansible, os aliases equivalem a:

```bash
ssh -t <servidor> 'mkdir -p ~/projetos/<pasta> && cd ~/projetos/<pasta> && tmux new-session -A -s claude-<pasta> claude'
```

## Configuração

Toda a configuração do Relay fica no `relay.env` (variáveis `RELAY_` com `__` no lugar de
`:`, por exemplo `RELAY_Relay__Workflow__Composer=true`). Valores padrão estão em
[appsettings.json](src/Altivy.PocketRelay.Host/appsettings.json). A configuração é validada
na partida: um valor inválido impede o Relay de subir e o log diz qual.

### Geral

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `DryRun` | `true` | `true` só registra o que faria; `false` publica no Teams. |
| `CorrelationKeyFile` | — | Arquivo `0600` com a chave HMAC (mínimo 32 bytes, Base64). |
| `RequestTimeToLive` | `00:15:00` | Prazo de cada pedido (entre 1 e 60 min); sem resposta, é recusado. |
| `Persistence:DatabaseFile` | `~/.local/share/pocketrelay/pocketrelay.db` | Banco SQLite (pasta `0700`, arquivo `0600`). No container: `/var/lib/pocketrelay/pocketrelay.db`. |

### Canal Teams (`Workflow`)

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `Workflow:WebhookUrlFile` | — | Arquivo `0600` com a URL do gatilho (tratada como secret). |
| `Workflow:AllowedHost` | — | Hostname exato do gatilho. Obrigatório fora de DryRun. |
| `Workflow:AllowedPollingHosts` | — | Hostnames aceitos na URL de acompanhamento, quando diferem do gatilho. |
| `Workflow:AuthMode` | `bearer` | `url-secret` (gatilho *Anyone*, URL com `sig`, adotado para operação contínua) ou `bearer` (token de ~1 h em `BearerTokenFile`, sem renovação automática). |
| `Workflow:BearerTokenFile` | — | Arquivo `0600` com o bearer, no modo `bearer`. |
| `Workflow:InfoBranch` | `false` | `true` quando o Workflow tem o ramo `relay.kind = info` (tutorial 4.4). Sem ele não há avisos nem respostas. |
| `Workflow:Composer` | `false` | `true` mantém o cartão de composição (tutorial 4.4.1). |
| `Workflow:ComposerTimeToLive` | `1.00:00:00` | Validade de cada cartão de composição (5 min a 7 dias). |
| `Workflow:PollInterval` | `00:00:10` | Intervalo de consulta da resposta assíncrona (respeita `Retry-After`). |
| `Cards:MaxCardBytes` | `26000` | Tamanho máximo de cada cartão (4000 a 27000). O conteúdo vai sempre completo. |
| `Cards:Continuation` | `false` | Divide conteúdo grande em cartões numerados; exige `InfoBranch=true`. |

### Respondente autorizado (`Responder`)

| Chave | Descrição |
| --- | --- |
| `Responder:AllowedObjectId` | Object ID Entra do respondente configurado (outras identidades entram por [pareamento](#identidades-e-pareamento)). |
| `Responder:AllowedTenantId` | Tenant ID Entra desse respondente. |

Respostas e mensagens de outra identidade são ignoradas e registradas no log (com um id curto,
sem o id completo); nada é executado.

### Identidades e pareamento

Além da identidade configurada em `Responder`, outras pessoas podem ser autorizadas por
**pareamento**, sem editar a configuração: o código é gerado **no host**, então só quem tem
acesso ao servidor pode autorizar alguém.

1. No servidor: `Altivy.PocketRelay.Host --pair [canal]` (no container:
   `relay-compose run --rm relay --pair`). Sai um código de 8 dígitos, de uso único, válido por
   `Identity:PairingCodeTimeToLive` (10 min).
2. A pessoa envia `/parear <código>` pelo canal. Sem resposta = código errado, expirado ou
   já usado; cinco tentativas erradas invalidam o código.
3. Ela passa a usar comandos, mensagens e aprovações como a identidade configurada.
   `/identidades` lista quem está autorizado e `/esquecer <id>` revoga um pareamento.

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `Identity:Pairing` | `true` | `false` desliga novos pareamentos (os já feitos continuam valendo até `/esquecer`). |
| `Identity:PairingCodeTimeToLive` | `00:10:00` | Validade de cada código (1 a 60 min). |

As identidades pareadas ficam no banco do Relay (`identities`), junto com as sessões.

### Agentes (`Agents`) e canais (`Channels`)

`Agents` é a lista de agentes (`Name`, `Type`, `Enabled`); `Sources`, o nome antigo, ainda é
lido (com aviso no log), mas não pode ser usado junto com `Agents`. Lista vazia equivale a uma
agente `agent-host` chamado `vscode`. Tipos implementados: `claude-code`, `acp` (Copilot CLI e
outros agentes ACP), `claude-hooks` (sessões abertas no terminal) e `agent-host`; `copilot-cli` e `codex-cli` só são aceitos com
`Enabled=false`.

`Channels` é a lista de canais (`Name`, `Type`, `Enabled`). Lista vazia equivale ao canal
`teams` do tipo `teams-workflow`, o único implementado; `telegram`, `slack` e `whatsapp` só são
aceitos com `Enabled=false`. O nome do canal fica gravado nos vínculos conversa↔sessão: ao
renomeá-lo, use `/usar <id>` para vincular de novo a sessão ativa.

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `Agents:N:Command` | `copilot --acp` | Comando do agente `acp` (Agent Client Protocol por stdio), separado por espaços e executado sem shell. |
| `Acp:StartTimeout` / `Acp:StopTimeout` | `00:01:00` / `00:00:10` | Prazo para negociar e criar ou carregar a sessão ACP, e para o processo sair. |
| `ClaudeCode:Executable` | `claude` | CLI do Claude Code (no container: `/usr/local/bin/claude`, montado do host). |
| `ClaudeCode:Model` | — | `--model`; vazio usa o padrão do CLI. |
| `ClaudeCode:SettingSources` | `project` | `--setting-sources`. `project` ignora as regras de permissão do usuário, para que as aprovações venham ao Teams. |
| `ClaudeCode:StartTimeout` | `00:00:30` | Prazo para o processo responder ao `initialize`. |
| `ClaudeCode:StopTimeout` | `00:00:10` | Prazo para o processo sair após fechar a entrada; depois é encerrado. |
| `Sessions:AllowedRoots` | HOME | Pastas onde `/nova` pode criar sessões (caminhos reais; um link que aponte para fora é recusado). No container, vem de `RELAY_PROJECTS_DIR`. |
| `Sessions:DefaultAgent` | primeiro conversacional | Fonte usada por `/nova` sem agente. |
| `AgentHost:Endpoint` | — | WebSocket do Agent Host, **somente loopback**. |
| `AgentHost:TokenFile` | — | Arquivo `0600` com o token do Agent Host. |
| `AgentHost:ChatChannel` | — | Chat existente, `ahp-chat:/<id>` (descubra com `--list-chats`). |
| `AgentHost:EchoTimeout` / `ReconnectDelay` | `15 s` / `5 s` | Espera pelo eco do Agent Host e intervalo de reconexão. |

### Variáveis do compose (`.env`)

| Variável | Descrição |
| --- | --- |
| `RELAY_UID` / `RELAY_GID` | Seu `id -u` / `id -g`: dono dos secrets, dos projetos e de `~/.claude`. |
| `RELAY_CONFIG_DIR` | Pasta do `relay.env` e dos secrets. |
| `RELAY_DATA_DIR` | Dados persistentes (banco e HOME do container). |
| `RELAY_PROJECTS_DIR` | Pasta de projetos pelo caminho real. |
| `RELAY_CLAUDE_DIR` / `RELAY_CLAUDE_BIN` | `~/.claude` e o binário nativo do Claude Code. |
| `HTTPS_PROXY` / `HTTP_PROXY` / `NO_PROXY` | Proxy de saída, se houver. |
| `RELAY_BASE_IMAGE` | Imagem base (padrão `mcr.microsoft.com/dotnet/sdk:10.0`; `runtime:10.0` para usar só o Agent Host). |

## Operação

```bash
alias relay-compose='podman compose -f compose.yaml -f compose.podman.yaml'   # ou: docker compose

relay-compose logs -f relay            # acompanhar (Podman: veja a nota abaixo)
relay-compose restart relay            # depois de editar o relay.env
relay-compose down                     # parar
git pull && relay-compose up -d --build   # atualizar
```

- **Reinício é seguro:** sessões, vínculos e o cartão de composição aberto ficam no SQLite.
  Os processos do Claude Code são encerrados de forma limpa e retomados com `--resume` na
  próxima mensagem, sem repetir ações.
- **Uma instância só:** não rode o container junto com outra instância (serviço nativo
  `pocket-relay.service` ou `dotnet run`); elas disputariam o mesmo
  cartão de composição. No serviço nativo, use `systemctl --user restart|stop|status
  pocket-relay.service` e o log em `~/.local/state/pocketrelay/relay.log`.
- **Backup:** `RELAY_DATA_DIR/pocketrelay.db` (sessões) e `RELAY_CONFIG_DIR` (configuração).
  As conversas estão em `~/.claude/projects`.
- **Logs** não contêm secrets nem o conteúdo das mensagens. Em Podman rootless com driver
  `journald`, `podman logs` pode vir vazio; use `--log-driver k8s-file` ou leia o journal
  com permissão.

## Diagnóstico

Os modos de diagnóstico usam a mesma configuração e encerram em seguida, sem iniciar o
Relay. Rode-os no container com `relay-compose run --rm relay <modo>`:

| Modo | O que faz | Saída |
| --- | --- | --- |
| `--novo-cartao` | Descarta o registro do cartão de composição aberto. O Relay em execução percebe na próxima consulta e publica um cartão novo no chat do Workflow, sem reiniciar. Use quando o cartão sumiu do Teams (chat apagado ou limpo). | `0` descartado ou já ausente, `1` sem canal Teams |
| `--pair [canal]` | Gera o código de pareamento de uma identidade nova (8 dígitos, uso único, 10 min) para o canal informado ou o primeiro habilitado. | `0` com código, `1` pareamento desligado, `2` canal desconhecido |
| `--probe-acp <pasta> [--approve] [--command "copilot --acp"]` | O mesmo roteiro do `--probe-claude` com um agente ACP real (por padrão o Copilot CLI). | `0` com permissão e fim de turno, `1` falha, `2` uso incorreto |
| `--probe-ahp-turn <ahp-chat:/id> [texto]` | Inicia um turno inofensivo num chat **existente** do Agent Host como cliente adicional e mostra se o host aceitou e o que o agente respondeu (S5-01). Use somente num chat descartável. | `0` com turno concluído, `1` recusado ou falho, `2` uso incorreto |
| `--probe-claude <pasta> [--approve]` | Sessão real do Claude Code na pasta: pede a criação de `pocket-relay-probe.txt` e responde à permissão no terminal (recusa por padrão). Não usa o Teams; custa um turno. | `0` com permissão e fim de turno, `1` falha, `2` uso incorreto |
| `--probe-teams` | Publica um pedido de aprovação sintético pelo fluxo real (cartão, HMAC, Workflow, resposta assíncrona, respondente). Não executa nada. Respeita `DryRun`. | `0` aceito ou DryRun, `1` outro resultado, `2` configuração inválida |
| `--list-chats` | Lista sessões e chats do Agent Host (somente leitura), para escolher `AgentHost:ChatChannel`. | `0` com chats, `2` sem chats, `1` falha |

Problemas comuns:

| Sintoma | Causa provável |
| --- | --- |
| O Relay não sobe e o log cita uma chave | Configuração inválida (ex.: `relay.env` com aspas, secret sem `chmod 600`). |
| Nenhum cartão de composição no Teams | `DryRun=true`, `Workflow:Composer=false` ou URL/host do Workflow incorretos. Se o chat foi apagado ou limpo, o Relay ainda espera o cartão antigo (até `Workflow:ComposerTimeToLive`): rode `--novo-cartao` no host. |
| Comandos funcionam mas não há respostas | Falta o ramo `relay.kind = info` ou `Workflow:InfoBranch=false`. |
| `/nova` recusa a pasta | Fora de `RELAY_PROJECTS_DIR`, inexistente ou link para fora dela. |
| Nenhum cartão de permissão | `ClaudeCode:SettingSources` incluindo `user` com regras que já aprovam a ferramenta. |
| `/terminal` devolve caminho que o terminal não encontra | `RELAY_PROJECTS_DIR` não é o caminho real. |

## Segurança

- **Somente saída:** sem ingress, porta ou bot; Teams Workflow por webhook com host
  aprovado, redirects desligados e URL de acompanhamento validada.
- **Só identidades autorizadas:** a configurada (object ID e tenant Entra) e as pareadas por
  código gerado no host, conferidas em cada resposta e mensagem; token de correlação
  HMAC-SHA256 de uso único, ligado à fonte e à sessão.
- **Falha fechada:** permissão sem resposta no prazo é recusada, e pedidos de controle que o
  Relay não entende recebem erro; nenhuma ferramenta é aprovada sem um clique autorizado.
- **Secrets em arquivos `0600`**, nunca em variáveis, argumentos, `.env`, logs ou cartões.
- **Container rootless e somente leitura**, com `cap_drop: ALL` e `no-new-privileges`.
- O conteúdo das ferramentas vai completo para o Teams (decisão do produto): use o Relay
  só em chats que você controla.

## Limitações conhecidas

- **Ferramentas do agente rodam no container.** O Bash do Claude Code só encontra o que
  existe na imagem (SDK .NET, `git`, `bash`, `curl`). Para outras ferramentas, use uma
  imagem base própria em `RELAY_BASE_IMAGE`.
- **Somente Teams**; o chat é o 1:1 com o bot do Fluxos de trabalho, então o pareamento de
  outras identidades só tem efeito em chats compartilhados (e nos canais futuros).
- **Uma instância** do Relay por chat do Teams.
- **Agent Host:** o Relay responde perguntas e aprovações, mas ainda não envia mensagens
  livres ao chat do VS Code.
- Após o primeiro clique, o Teams substitui o cartão por "Thanks for your response"; a
  decisão aparece no aviso seguinte.

## Desenvolvimento

```bash
dotnet build Altivy.PocketRelay.sln
dotnet test Altivy.PocketRelay.sln                      # unidade + ponta a ponta local
dotnet test Altivy.PocketRelay.sln --filter Category=Unit
dotnet format Altivy.PocketRelay.sln --verify-no-changes
```

- **Projetos:** `Domain` (eventos e sessões), `Application` (roteador, ponte de
  interações, validação, configuração), `Channels.Teams`, `Agents.ClaudeCode`,
  `Agents.AgentHost`, `Persistence.Sqlite` e `Host` (composition root e diagnósticos).
- **Testes:** unitários (Moq, Shouldly), contrato do stream-json com mensagens reais
  gravadas do Claude Code 2.1.332 (`test/.../ClaudeCode/Fixtures`) e ponta a ponta local com
  Agent Host e Teams Workflow simulados.
- **Imagem:** `podman build -f Containerfile -t localhost/pocketrelay .`
- **CI/CD e releases:** gerenciados pelo [Groundwork](.github/CI-CD.md). O `ci.yml` roda
  higiene do PR, Gitleaks, build/testes/format e o pacote Native AOT de cada RID; o único check
  obrigatório é `Result`. Releases saem por release-please (Conventional Commits), com candidata
  `rc` aprovada antes da estável ([estratégia](docs/estrategia-de-release.md),
  [runbook](docs/runbooks/release.md)). Os assets AOT saem com atestação de proveniência do GitHub,
  além do `SHA256SUMS` e do SBOM (`gh attestation verify <arquivo> -R altivy-it/PocketRelay`).
- **Pacote AOT local** (Podman ou Docker, toolchain cruzado em container):
  `pwsh tools/scripts/ci/Publish-NativeAot.ps1 -Rid linux-x64 -Version 0.0.0-local -ProjectPath src/Altivy.PocketRelay.Host/Altivy.PocketRelay.Host.csproj -PackageName pocket-relay -Publisher Altivy -NamespaceBaseUri https://github.com/altivy-it/PocketRelay -SmokeScript tools/scripts/Test-NativeAot.ps1`
  (saída em `artifacts/native-aot/<rid>/`). O smoke confere o conteúdo e, no RID da máquina,
  sobe o Relay em DryRun e roda o hook.
- **Execução local sem container** (somente para desenvolvimento):
  `set -a; . ~/.config/relay/relay.env; set +a; dotnet run --project src/Altivy.PocketRelay.Host`.

## Documentação

- [Tutorial do Teams](docs/tutorial-teams-session.md): Workflow, secrets, primeira interação.
- [Plano 031 e tarefas](docs/specs/031-sessao-remota/): sessão remota multicanal, homologação R-1 a R-8.
- ADRs: [004](docs/adr/adr-004-remote-copilot-teams.md),
  [005](docs/adr/adr-005-fontes-de-agente.md) e
  [006](docs/adr/adr-006-sessao-remota-multicanal.md).
- Release: [estratégia](docs/estrategia-de-release.md), [integridade](docs/release-integrity.md),
  runbooks de [release](docs/runbooks/release.md) e [candidata](docs/runbooks/release-preview.md).
