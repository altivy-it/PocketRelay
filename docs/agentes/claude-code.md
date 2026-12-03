# Agente Claude Code

Cada sessão do Claude Code é um processo `claude -p` em stream-json na pasta da sessão. Todo
pedido de permissão vem ao Relay (`--permission-prompt-tool stdio`) e vira um cartão no canal;
sem resposta no prazo, é recusado. As conversas ficam no `~/.claude` do host, o mesmo do
terminal: por isso `/terminal` e `/retomar` continuam a mesma conversa
([uso](../uso.md#passar-a-sessão-para-o-terminal-e-voltar)).

O contrato stream-json foi validado com o Claude Code **2.1.332**.

## Configuração

```bash
RELAY_Relay__Agents__0__Name=claude
RELAY_Relay__Agents__0__Type=claude-code
```

| Chave | Padrão | Descrição |
| --- | --- | --- |
| `ClaudeCode:Executable` | `claude` | CLI do Claude Code (no container: `/usr/local/bin/claude`, montado do host). |
| `ClaudeCode:Model` | — | `--model`; vazio usa o padrão do CLI. |
| `ClaudeCode:SettingSources` | `project` | `--setting-sources`. `project` ignora as regras de permissão do usuário, para que as aprovações venham ao canal. |
| `ClaudeCode:StartTimeout` | `00:00:30` | Prazo para o processo responder ao `initialize`. |
| `ClaudeCode:StopTimeout` | `00:00:10` | Prazo para o processo sair após fechar a entrada; depois é encerrado. |
| `Sessions:AllowedRoots` | HOME | Pastas onde `/nova` pode criar sessões (caminhos reais; um link que aponte para fora é recusado). No container, vem de `RELAY_PROJECTS_DIR`. |
| `Sessions:DefaultAgent` | primeiro conversacional | Agente usado por `/nova` sem agente. |

Confira o agente sem o canal com `--probe-claude <pasta>` ([diagnóstico](../operacao.md#diagnóstico)).

## Sessões abertas no terminal (modo ausente)

As sessões que você abre direto no terminal (`cl -d api`, `claude`, `claude --bg`) não são do
Relay, mas podem avisar e pedir aprovação pelo canal quando você sair de perto. Elas falam com
o Relay pelos **hooks do Claude Code**, através do cliente `pocket-relay-hook` e de um socket
Unix privado (`$XDG_RUNTIME_DIR/pocketrelay/hooks.sock`, pasta `0700`, socket `0600`, só o seu
usuário).

| Modo | O que acontece |
| --- | --- |
| **Presente** (padrão) | Nada muda: pedidos de permissão aparecem só no terminal. |
| **Ausente** (`/ausente`) | Cada pedido de permissão vira um cartão **Aprovar/Recusar** no canal; fim de turno e "aguardando você" viram avisos. |

- O modo vale para todas as sessões do terminal e sobrevive a reinícios; `/status` mostra o
  modo atual, e o cartão de composição avisa quando ele está ligado.
- **Nunca aprova sozinho:** sem resposta dentro de `RequestTimeToLive`, o Relay parado ou o
  socket ausente, o hook não decide nada e o pedido continua no terminal.
- A conversa livre com uma sessão do terminal exige `/retomar`, a menos que ela tenha sido
  aberta com o channel do Pocket Relay ([conversar com a sessão do terminal](#conversar-pelo-canal-com-a-sessão-do-terminal-channels)).
  As sessões que o próprio Relay cria não carregam os hooks do usuário, então não há aviso em
  dobro.
- Pedidos que o Claude Code já aprova sozinho (comandos só de leitura, modo `auto`) não geram
  cartão.

**1. Ligar o agente no `relay.env`** e reiniciar o Relay:

```bash
RELAY_Relay__Agents__1__Name=terminal
RELAY_Relay__Agents__1__Type=claude-hooks
```

**2. Apontar o cliente** (Native AOT, ~2,5 MB, inicia em milissegundos). Ele vem no pacote da
release, ao lado do Relay:

```bash
ln -sfn ../lib/pocketrelay/current/pocket-relay-hook ~/.local/bin/pocket-relay-hook
```

Com o Relay em container, o cliente roda no host do mesmo jeito; monte também a pasta do
socket ([container](../container.md#sessões-abertas-no-terminal)).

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

**4. Usar:** antes de sair, envie `/ausente` no canal; ao voltar, `/presente`.

## Conversar pelo canal com a sessão do terminal (channels)

Com os [channels](https://code.claude.com/docs/en/channels-reference) do Claude Code, a
sessão aberta no terminal também recebe mensagens do canal: você continua no terminal e, de
longe, conversa com o **mesmo processo**, sem `/exit` nem `/retomar` (que reabrem a conversa
inteira e custam caro em conversas longas). O dono continua único: o Relay não abre um segundo
processo, ele entrega a mensagem à sessão que já está aberta.

| Peça | Papel |
| --- | --- |
| `pocket-relay-hook channel` | Servidor MCP de channel, registrado no escopo do usuário do Claude Code. Sobe em toda sessão, mas só age nas abertas com a flag abaixo; nas outras (inclusive as `claude -p` do Relay) fica inerte, sem ferramentas. |
| Socket dos hooks | O mesmo do modo ausente: o servidor de channel anuncia a sessão (id e pasta) e fica conectado enquanto ela durar. |
| Agente `terminal` (`claude-hooks`) | Lista essas sessões em `/chats`, liga a conversa do canal com `/conectar` e devolve respostas, aprovações e fim de turno. |

**Pré-requisitos:** o agente `terminal` ligado e o cliente apontado (passos 1 e 2 acima), os
hooks registrados (passo 3; o `Stop` fecha o turno no canal) e o servidor de channel
registrado. O `pocket-relay setup` faz isso quando o agente `terminal` está ligado; à mão:

```bash
claude mcp add -s user pocket-relay -- "$HOME/.local/bin/pocket-relay-hook" channel
```

**Uso:**

1. Abra a sessão no terminal com o channel. Com os [aliases](#aliases-do-terminal), passe a
   flag depois de `--`:

   ```bash
   claude --dangerously-load-development-channels server:pocket-relay
   cl -d api -- --dangerously-load-development-channels server:pocket-relay
   ```

   O Claude Code pede confirmação da flag de desenvolvimento ao abrir (esperado no research
   preview). O canal recebe o aviso **Sessão do terminal com o canal**, com o comando para
   conectar.
2. No canal, `/chats terminal` (ou só `/chats`) lista as sessões abertas com o channel, e
   `/conectar <id>` liga a conversa a uma delas.
3. Escreva no canal: a mensagem vira turno na sessão do terminal. O Claude responde com a
   ferramenta `reply`, que traz a resposta ao canal, e o fim do turno chega pelo hook `Stop`.
   Se o Claude não usar a `reply`, o fim do turno traz a última mensagem dele.
4. Pedidos de permissão aparecem no terminal **e** como cartão no canal; vale a primeira
   resposta. O hook `PermissionRequest` não abre um segundo cartão para a sessão conectada.
5. `/espelho tudo` também traz ao canal o fim dos turnos digitados no terminal; `/espelho teams`
   (padrão) mostra só os turnos enviados pelo canal.
6. `/terminal` ou `/encerrar` soltam a sessão do canal; ela continua aberta no terminal.

`/status` mostra qual modo vale para as sessões do terminal: **channels** (quantas estão
abertas e conectadas) ou **fluxo atual**, com o motivo.

**Recuo para o fluxo atual.** O Relay confere, sem abrir sessão, se channels entrega
mensagens nesta conta: lê `claude auth status --json` e as configurações gerenciadas
(`/etc/claude-code/managed-settings.json`, `managed-settings.d/` e o cache da organização em
`~/.claude/remote-settings.json`). Em conta **Team ou Enterprise**, channels só vale com
`channelsEnabled: true`, que um Owner precisa ligar; conta pessoal passa; na dúvida, recuo,
porque a mensagem descartada não dá erro. Sem channels, as sessões seguem como antes: um dono
por vez com `/exit` + `/retomar`, e aprovações com `/ausente`. O aviso de abertura, o `/chats`
e o `/status` dizem o motivo e o que usar.

**Limites:**

- Channels está em research preview: a flag não aparece no `--help` e o contrato pode mudar.
- Só sessões interativas: `-p`, SDK e `--bg` ignoram a flag.
- O channel não interrompe o turno (`/parar` responde que é só no terminal, com Esc).
- Com a sessão fechada, o canal avisa e para de entregar; mensagens enviadas antes disso, com
  o Claude ocupado, chegam juntas no próximo turno.
- Depois de `/clear` ou de trocar de conversa dentro da sessão, o fim de turno deixa de chegar
  ao canal (o id da sessão muda); abra a sessão de novo.

## Aliases do terminal

Os aliases ligam o terminal da sua máquina ao servidor do Relay: abrem o Claude Code numa
sessão `tmux` persistente no servidor, por `ssh`, e são o que o `/terminal` devolve. Num
ambiente gerenciado por Ansible, eles costumam ser instalados pelo playbook da estação
(exemplo fictício: role `copilot_host` do `workstation-ansible`, tag `claude-remote`).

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

Sem os aliases, o equivalente é:

```bash
ssh -t <servidor> 'mkdir -p ~/projetos/<pasta> && cd ~/projetos/<pasta> && tmux new-session -A -s claude-<pasta> claude'
```

## Colar texto e prints pelo ssh

Com o Claude Code no servidor (via `cl`), texto e imagem se comportam de jeitos diferentes:

| O que colar | Como |
| --- | --- |
| Texto | `Ctrl+Shift+V` no terminal da sua máquina: o terminal digita o texto na sessão remota. |
| Imagem (print) | O `Ctrl+V` do Claude Code lê a área de transferência **do servidor**, que não tem o seu print. Envie a imagem para o servidor e passe o caminho ao Claude. |

O helper `printrelay` faz o envio da imagem num passo. Num ambiente gerenciado por Ansible,
ele costuma vir do playbook da estação junto com os outros helpers do terminal (exemplo
fictício: role `terminal` do `workstation-ansible`), instalado em
`~/.local/lib/<estacao>/printrelay.sh` e carregado pelo `~/.bashrc`/`~/.zshrc`.

**Uso:**

1. Copie o print para a área de transferência (PrintScreen, recorte ou "Copiar imagem").
2. Num terminal **da sua máquina** (fora do `ssh`), rode:

   ```bash
   printrelay              # nome automático: print-AAAAMMDD-HHMMSS.png
   printrelay erro-teams   # nome escolhido: erro-teams.png
   ```

   A saída é o caminho no servidor (ex.: `~/prints/erro-teams.png`), que já fica na área
   de transferência.
3. Na sessão do Claude Code, digite `veja ` e cole o caminho com `Ctrl+Shift+V`. O Claude lê
   a imagem do disco do servidor.

O `printrelay` lê a imagem com `wl-paste` (Wayland) ou `xclip` (X11), grava no servidor por
uma única conexão `ssh` sem senha (`BatchMode`) numa pasta privada (`umask 077`) e apaga o
arquivo temporário local. `PRINTRELAY_HOST` e `PRINTRELAY_DIR` trocam o servidor e a pasta
de destino sem reinstalar.

Sem o helper, o equivalente manual é:

```bash
# Wayland (no X11: xclip -selection clipboard -target image/png -out)
wl-paste --type image/png | ssh <servidor> 'umask 077 && mkdir -p ~/prints && cat > ~/prints/print.png'
```

Depois, no Claude Code: `veja ~/prints/print.png`. Alternativas: `scp` do arquivo ou, no
VS Code Remote-SSH, arrastar a imagem para o explorador e referenciar o caminho.

## Problemas comuns

| Sintoma | Causa provável |
| --- | --- |
| `/nova` recusa a pasta | Fora de `Sessions:AllowedRoots` (`RELAY_PROJECTS_DIR` no container), inexistente ou link para fora dela. |
| Nenhum cartão de permissão | `ClaudeCode:SettingSources` incluindo `user` com regras que já aprovam a ferramenta. |
| `/terminal` devolve caminho que o terminal não encontra | No container, `RELAY_PROJECTS_DIR` não é o caminho real. |
| `/chats terminal` diz que channels está indisponível | Conta Team/Enterprise sem `channelsEnabled`, sem login ou com provedor de nuvem; as sessões seguem com `/ausente` e `/exit` + `/retomar`. |
| A sessão abriu com a flag mas não aparece em `/chats` | Servidor `pocket-relay` não registrado (`claude mcp get pocket-relay`), Relay parado ou pasta fora de `Sessions:AllowedRoots`. |
| Bash do agente não encontra `git` | Relay em container com a imagem mínima ([ferramentas do agente](../container.md#ferramentas-do-agente)). |
| `Ctrl+V` não cola o print no Claude pelo `ssh` | A área de transferência lida é a do servidor; envie a imagem com `printrelay` ([colar prints](#colar-texto-e-prints-pelo-ssh)). |
| `printrelay` falha ao enviar | `ssh <servidor> true` precisa entrar sem senha (chave carregada no agente). |
