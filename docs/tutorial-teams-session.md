# Tutorial: Teams e uma sessão existente do VS Code no worker

## 1. O que vamos configurar

```text
VS Code <-> Agent Host da sessão <-> worker <-> Workflow <-> Teams
```

O objetivo é responder pelo Teams a uma pergunta estruturada ou aprovação
pendente **desta mesma conversa**, sem criar uma sessão substituta.

Há dois tipos de "canal", que não são intercambiáveis:

| Informação | Exemplo | Onde configurar |
| --- | --- | --- |
| Destino no Teams | Chat consigo mesmo ou canal de uma equipe | Ação do Workflow |
| Canal AHP do chat do agente | `ahp-chat:/<identificador>` | `AgentHost:ChatChannel` no worker |
| Sessão AHP | `ahp-session:/<identificador>` | Usada para descobrir o chat; não é `ChatChannel` |
| URL do webhook | URL HTTPS gerada pelo Workflow | Arquivo privado `workflow.url` |

O worker **não precisa do ID do canal Teams nem do link da conversa Teams**.
Quem sabe onde publicar é o Workflow. O worker recebe somente sua URL.

Este tutorial usa Linux e o SDK .NET 10 já previsto no projeto. Não instala
dependências, não cria recursos automaticamente e não comprova homologação.
Os menus podem variar conforme idioma, versão e política do tenant.

### Antes de começar: limites reais

- Os testes locais usam simuladores. O retorno Teams -> sessão real continua
  dependendo de prova no seu ambiente.
- A documentação Microsoft demonstra `202 + Location` com o gatilho **When an
  HTTP request is received**. Isso não comprova que a mesma ação Response
  funcione com o gatilho **When a Teams webhook request is received**. Vamos
  verificar essa compatibilidade antes de considerar a integração pronta.
- O worker atual conecta por WebSocket TCP em loopback. Um endpoint do editor
  disponível somente por socket Unix não é compatível com este cliente.
- Só há suporte aos eventos de pergunta e confirmação implementados no worker.
  Uma pergunta escrita como mensagem comum não necessariamente produz um pedido
  AHP. Também não é um chat livre com o Copilot pelo Teams.
- O cartão leva o **conteúdo completo** do pedido (comando, código, diff), sem
  cortes nem mascaramento (ADR-005). Ele fica no histórico do chat do Teams e nas
  execuções do Workflow; ligue "Entradas/Saídas seguras" no fluxo depois da
  homologação para não guardar o conteúdo no histórico de execuções.

## 2. Escolher onde receber no Teams

### 2.1 Chat consigo mesmo: destino originalmente previsto

1. Abra o Microsoft Teams com sua conta corporativa.
2. Em **Chat**, abra a conversa com você mesmo.
3. Localize o aplicativo **Workflows / Fluxos de trabalho**, pelo menu de
   aplicativos ou pela busca do Teams.
4. Verifique se consegue abrir e criar um fluxo. Se estiver bloqueado, solicite
   a liberação ao administrador; não contorne a política.

**Atenção:** conseguir abrir o chat consigo mesmo não significa que a ação de
cartão do conector possa publicar nele. Essa seleção será testada na etapa 4.
Se o conector oferecer somente uma conversa com o Flow bot, isso é outro destino.
Não considere equivalente sem uma decisão explícita.

### 2.2 Se você realmente quiser um canal de equipe

O plano original usa chat consigo mesmo. Use esta alternativa somente se decidir
explicitamente mudar o destino.

1. No Teams, abra uma equipe de teste aprovada.
2. No menu **...** da equipe, escolha **Adicionar canal**.
3. Defina um nome, por exemplo `bridge-homologacao`.
4. Escolha um tipo permitido para os participantes e dados de teste. Um canal
   padrão é visível aos membros da equipe; não o use para conteúdo privado.
5. Se o canal já existe, basta confirmar que você pode publicar nele.
6. Abra **... > Workflows** no canal, ou configure o fluxo pelo aplicativo
   Workflows/portal do Power Automate.

Os modelos "Enviar alertas de webhook para um canal" ajudam a localizar o
gatilho, mas um modelo apenas de notificação **não basta** para este worker.
Precisamos da ação que aguarda a resposta ao cartão.

## 3. Obter sua identidade autorizada

O worker aceita **um único respondente**, definido por dois GUIDs do Entra.
Nome, e-mail, ID de equipe e ID de canal não substituem esses GUIDs.

1. Abra o [centro de administração Microsoft Entra](https://entra.microsoft.com/).
2. Confirme que está no diretório da conta usada no Teams.
3. Em **Identidade > Usuários > Todos os usuários**, abra seu próprio usuário.
4. Copie o **Object ID / ID do objeto** para `RESPONDER_OBJECT_ID`.
5. Na visão geral do diretório, copie o **Tenant ID / ID do locatário** para
   `RESPONDER_TENANT_ID`.
6. Se não tiver acesso a essas telas, peça os dois valores ao administrador.

Esses identificadores não são senhas. Ainda assim, não publique configurações ou
evidências contendo dados organizacionais desnecessários.

## 4. Criar o Workflow interativo

### 4.1 Criar o gatilho

1. Abra [Power Automate](https://make.powerautomate.com/) com a mesma conta.
2. Selecione o ambiente corporativo autorizado.
3. Crie um fluxo e procure o gatilho do Microsoft Teams:
   **When a Teams webhook request is received**
   (**Quando uma solicitação de webhook do Teams é recebida**).
4. Nomeie o fluxo, por exemplo `Relay - Homologacao`.
5. Em **Who can trigger the flow?**, prefira **Specific users in my tenant**.
6. Preencha explicitamente a identidade autorizada a chamar o webhook. Não deixe
   a lista vazia: isso pode ampliar o acesso ao tenant.

**Quem chama o webhook** e **quem responde ao cartão** são verificações
distintas. Na prova você pode usar sua própria identidade para ambas, mas o
worker continua validando separadamente a identidade do respondente.

Não escolha **Anyone** só para evitar configurar OAuth. Esse modo exige aprovação
explícita; se aprovado, a URL passa a ser uma credencial e o worker deve usar
`Workflow:AuthMode=url-secret`, sem bearer.

> **Decisão de 2026-11-30**: para operação contínua o desenvolvedor aprovou o modo
> **Anyone** + `url-secret`, igual a um Workflow já existente no tenant. No modo
> `bearer` o token dura cerca de 1 hora e o host não consegue renová-lo por causa do
> Acesso Condicional. Com Anyone, a URL tem `sig`, não expira, e o `Location`
> também dispensa bearer (verificado). Cuidados obrigatórios:
>
> - Copie a URL só com **Copy URL** e grave-a com entrada oculta (etapa 5). Não abra
>   o painel do gatilho em ferramentas que registram a tela ou a página.
> - Se a URL vazar, troque a chave: **Salvar como** cria um fluxo com `sig` novo;
>   depois ligue a cópia, apague o fluxo antigo e grave a URL nova.
> - O worker continua aceitando apenas respostas a cartões que ele publicou (HMAC de
>   uso único) e do respondente configurado.

### 4.2 Adicionar o cartão que aguarda resposta

1. Adicione a ação Microsoft Teams **Post adaptive card and wait for a response**
   (**Publicar cartão adaptável e aguardar uma resposta**).
2. Renomeie essa ação para `WaitForCard`. Isso facilita as expressões abaixo.
3. Autentique a conexão Teams pelo login corporativo normal.
4. Configure **Post as / Publicar como** conforme o conector e a política.
5. Em **Post in / Publicar em**, selecione o destino:
   - para chat consigo mesmo, verifique se esse chat exato é aceito;
   - para canal de equipe aprovado, selecione **Channel**, a equipe e o canal.
6. No campo do cartão, use a guia **Expression / Expressão**:

   ```text
   triggerBody()?['attachments']?[0]?['content']
   ```

7. Não coloque o envelope inteiro em vez de `content`.
8. Não troque por **Post card** ou **Post message**, que não aguardam o clique.

Se o chat consigo mesmo não for selecionável ou for recusado na execução, pare
e registre o bloqueio. Um canal ou chat com o bot não é um fallback automático.

### 4.3 Montar o retorno da resposta

1. Após `WaitForCard`, tente adicionar a ação **Response / Resposta** do conector
   de solicitações.
2. Configure status final **200**.
   Em Headers, use `Content-Type: application/json`.
3. Monte o corpo com duas propriedades:

   | Propriedade | Valor pela guia Expressão |
   | --- | --- |
   | `responder` | `body('WaitForCard')?['responder']` |
   | `data` | `body('WaitForCard')?['data']` |

   O formato final deve ser um objeto, não uma string contendo JSON:

   ```json
   {
     "responder": {
       "objectId": "<identidade produzida pelo conector>",
       "tenantId": "<tenant produzido pelo conector>"
     },
     "data": {
       "correlationToken": "<valor recebido no clique>",
       "decision": "<decisao recebida no clique>"
     }
   }
   ```

   Esse JSON ilustra a forma. **Não fixe os valores de `responder`** usando seus
   GUIDs de configuração. A identidade tem que vir da saída autenticada do
   conector, não de um input ou dos dados do cartão.

4. Abra **Settings / Configurações** da ação Response e habilite
   **Asynchronous response / Resposta assíncrona**.
5. Salve o fluxo.
6. Se o designer impedir essa combinação de gatilho e Response, se a opção não
   existir ou se a validação falhar, **pare aqui**. Esse é um bloqueio de
   compatibilidade do desenho atual, não falta de um ID de canal.
7. Não substitua silenciosamente o gatilho por HTTP Request: isso exige decisão
   de arquitetura, verificação de licença/política e nova homologação.

O contrato exigido pelo código é:

```text
POST no trigger -> 202 com Location absoluto HTTPS
GET no Location enquanto espera -> 202
GET no Location após o clique -> 200 com {responder, data}
```

Um POST aceito ou um cartão visível, isoladamente, não provam esse retorno.
Com `Workflow:AuthMode=bearer`, o worker envia o mesmo bearer no POST e no GET
de acompanhamento: o `Location` de um gatilho autenticado responde
`401 DirectApiAuthorizationRequired` sem ele (verificado em 2026-11-30). O bearer
só é enviado a hosts aprovados (`AllowedHost`/`AllowedPollingHosts`).

### 4.4 Ramo informativo: avisos, respostas do Relay e conteúdo grande

Cada payload enviado pelo Relay traz `relay.kind`: `interaction` (cartão com
botões, que aguarda a resposta) ou `info` (cartão sem botões: partes de um
conteúdo maior que `Cards:MaxCardBytes` e, nas próximas fases, avisos como
"turno concluído"). O fluxo das etapas 4.1 a 4.3 trata tudo como `interaction`.
Para usar `Cards:Continuation=true`, acrescente um ramo:

1. Entre o gatilho e `WaitForCard`, adicione **Condição** (*Condition*) com
   `triggerBody()?['relay']?['kind']` **é igual a** `info`.
2. No ramo **Verdadeiro**: ação **Publicar cartão em um chat ou canal** (*Post card
   in a chat or channel*), Bot do Flow, chat com o bot do Flow, destinatário você,
   cartão `triggerBody()?['attachments']?[0]?['content']`; depois uma ação
   **Resposta** com status `200` (o Relay não aguarda este ramo).
3. No ramo **Falso**: mova `WaitForCard` e a **Resposta** assíncrona existentes.
4. Salve e ligue `RELAY_Relay__Workflow__InfoBranch=true`. Com isso chegam os avisos
   (resposta do agente, fim de turno, erro) e as respostas do Relay aos comandos.
5. Opcional: ligue também `RELAY_Relay__Cards__Continuation=true` e teste com um pedido
   grande; as partes chegam numeradas e os botões ficam no último cartão.

Sem esse ramo, mantenha `Workflow:InfoBranch=false` e `Cards:Continuation=false`: os
avisos não são enviados (cada um ficaria esperando um clique) e um pedido maior que
`Cards:MaxCardBytes` não é publicado; o log registra o motivo.

### 4.4.1 Conversar pelo Teams: cartão de composição

O Workflow não recebe mensagens soltas do chat; por isso o Relay mantém **um cartão de
composição aberto** no chat com o bot do Flow: um campo de texto, **Enviar** e os atalhos
**Sessoes**, **Status**, **Parar**, **Terminal** e **Ajuda**. Ele usa o mesmo ramo
`interaction` (`WaitForCard` + Resposta assíncrona); **não exige mudança no Workflow**.

1. Faça a etapa 4.4 (as respostas do Relay chegam pelo ramo `info`).
2. No `relay.env`, ligue `RELAY_Relay__Workflow__InfoBranch=true`,
   `RELAY_Relay__Workflow__Composer=true` e `RELAY_Relay__DryRun=false`.
3. Inicie o Relay: `dotnet run --project src/Altivy.PocketRelay.Host`. O cartão chega no
   chat; digite `/ajuda` e clique em **Enviar**. A resposta chega como aviso
   "Pocket Relay" e um novo cartão de composição é publicado.
4. Texto comum vai para o agente da sessão ativa; comandos começam com `/` (veja
   `/ajuda`). Para mandar ao agente um texto que começa com `/`, use `//`.

Comportamento:

- cada cartão tem um token aleatório; resposta de um cartão antigo é descartada;
- quem respondeu é conferido pela identidade do conector (`Relay:Responder`); outra
  pessoa é ignorada sem resposta;
- se o cartão sumiu do chat (Teams apagou ou limpou a conversa), o Relay continua esperando o
  cartão antigo até a validade; no host, `Altivy.PocketRelay.Host --novo-cartao` (ou, com o
  serviço, `~/.local/lib/pocketrelay/current/Altivy.PocketRelay.Host
  --novo-cartao` com o `relay.env` carregado) descarta o registro e um cartão novo chega em
  segundos; com o cartão visível, `/novo-cartao` faz o mesmo pelo Teams. O chat com o bot do
  Fluxos de trabalho é recriado pelo Teams na primeira mensagem, sem conversa anterior;
- o novo cartão só é publicado quando a conversa sossega (5 s sem mensagens com a sessão
  parada, 20 s com o agente trabalhando), para ficar sempre por último no chat;
- o cartão fica aberto por `Workflow:ComposerTimeToLive` (padrão 24 h) e então é
  substituído; a URL de acompanhamento fica no banco do Relay, e um reinício retoma o
  mesmo cartão;
- sessões só podem ser criadas dentro de `Sessions:AllowedRoots` (padrão: o HOME).

### 4.4.2 Sessões do Claude Code pelo Teams

O agente conversacional é o Claude Code instalado no host do Relay (no `servidor-dev`, a
instalação nativa). Cada sessão é um processo `claude -p` na pasta escolhida; cada uso de
ferramenta chega como cartão **Aprovar/Recusar**, e um pedido sem resposta no prazo é recusado.

1. Confira o CLI sem Teams (custa um turno do modelo):
   `dotnet run --project src/Altivy.PocketRelay.Host -- --probe-claude ~/projetos/<pasta-de-teste>`.
   A saída mostra o pedido de permissão, a recusa e o fim do turno.
2. No `relay.env`, declare a fonte (mantenha também a `vscode` se usar o Agent Host):
   `RELAY_Relay__Agents__0__Name=claude` e `RELAY_Relay__Agents__0__Type=claude-code`.
3. Reinicie o Relay e, no cartão de composição, envie `/nova ~/projetos/api`. Depois mande
   o texto da tarefa; respostas, ferramentas e fim de turno chegam como avisos.
4. `/parar` interrompe o turno; `/terminal` libera a sessão e mostra o comando
   `cl -d <pasta> -r <id>`; `/retomar <id>` traz de volta para o Teams.

Para manter o Relay rodando sem sessão aberta (e de volta após reinício do host), use o serviço
de usuário `pocket-relay.service` da role `copilot_host` do `workstation-ansible` (tag
`pocket-relay`, opção `--enable-pocket-relay-service` do wrapper). Ele publica o commit atual do
clone, lê o mesmo `relay.env` e grava o log em `~/.local/state/pocketrelay/relay.log`.

### 4.5 Obter a URL e o bearer

1. Após salvar, volte ao gatilho e localize a URL gerada.
2. Guarde-a diretamente no arquivo privado `workflow.url`, conforme a etapa 5.
3. Anote **somente o hostname**, sem esquema, caminho nem query, para
   `WORKFLOW_ALLOWED_HOST`.
4. No modo autenticado, obtenha um access token por um fluxo OAuth autorizado.
   Não use senha, token GitHub ou token do Microsoft Graph.
5. Para nuvem pública, a documentação do gatilho remete ao audience
   `https://service.flow.microsoft.com/`. Outras nuvens usam outros audiences.
6. Se o Azure CLI já estiver instalado, autenticado na conta/tenant corretos e
   autorizado a obter esse token, você pode usar o exemplo da etapa 5. Não
   instale ferramentas, crie aplicações nem conceda consentimento só para
   contornar uma recusa.

O worker **não obtém nem renova tokens OAuth**. Ele relê o arquivo do bearer em
cada POST e em cada consulta ao `Location`. Para uma prova curta, use um token válido; operação contínua exige
um mecanismo de renovação aprovado. Não cole tokens em decodificadores online.

## 5. Preparar secrets no servidor do worker

Execute no servidor onde está o Agent Host, como o usuário dono da sessão.
Os comandos abaixo pressupõem Bash, Python 3 e arquivos novos. Não sobrescreva
credenciais existentes sem verificar a origem e o uso.

```bash
set +x
umask 077
export SECRETS_DIR="$HOME/.config/relay"
install -d -m 700 "$SECRETS_DIR"
```

`SECRETS_DIR` contém apenas um caminho. **Nenhum segredo deve ser exportado em
variável de ambiente**, inserido em argumentos ou gravado em appsettings.

Crie uma chave HMAC nova somente se ainda não existir:

```bash
python3 - <<'PY'
import base64
import os
import secrets
from pathlib import Path

path = Path(os.environ["SECRETS_DIR"]) / "correlation.key"
with path.open("x") as stream:
    stream.write(base64.b64encode(secrets.token_bytes(32)).decode() + "\n")
PY
```

Para inserir a URL sem mostrá-la no terminal nem no histórico:

```bash
python3 - <<'PY'
import getpass
import os
from pathlib import Path

value = getpass.getpass("Cole a URL do Workflow (entrada oculta): ").strip()
if not value.startswith("https://"):
    raise SystemExit("URL HTTPS obrigatoria; nenhum arquivo criado.")
path = Path(os.environ["SECRETS_DIR"]) / "workflow.url"
with path.open("x") as stream:
    stream.write(value + "\n")
PY
```

Para gravar um bearer já obtido pelo mecanismo corporativo, repita o procedimento
de entrada oculta usando `workflow.bearer` como nome do arquivo. Grave somente o
token, sem o prefixo `Bearer `.

**Alternativa condicional com Azure CLI já autorizado**, para nuvem pública:

```bash
(
  set -e
  set -o noclobber
  az account get-access-token \
    --resource https://service.flow.microsoft.com/ \
    --query accessToken --output tsv \
    > "$SECRETS_DIR/workflow.bearer"
  test -s "$SECRETS_DIR/workflow.bearer"
)
```

Se falhar, não prossiga com arquivo vazio nem mude para `Anyone`. Verifique
conta, tenant, audience, permissões e consentimento com o administrador.

Ainda falta `agent-host.token`: ele deve ser o token do host **que realmente
hospeda a sessão**, e não de qualquer processo encontrado. A próxima etapa
obtém esse valor sem imprimi-lo.

## 6. Descobrir o Agent Host e o chat desta sessão

Não há um comando de chat como "conectar ao Teams". A ligação é feita na
configuração do worker, apontando para um chat que já existe no Agent Host.

### 6.1 Obter a referência da sessão

1. No VS Code, mantenha a conversa desejada aberta.
2. No menu da sessão, procure a opção de copiar o link, se disponível.
3. Como alternativa, peça ao assistente a referência nativa da sessão atual,
   consultando a ferramenta de metadados da sessão.
4. Confirme o título e o projeto.
5. Use a URI `ahp-session:/...` devolvida. Não transforme automaticamente o UUID
   em `ahp-chat:/...`; esses recursos são distintos.

Se o link contiver um identificador de chat específico, preserve essa informação
e compare-a com o catálogo retornado a seguir. Não escolha automaticamente o
primeiro chat: uma sessão pode conter vários.

### 6.2 Inventariar hosts sem expor tokens

Confira primeiro os comandos disponíveis:

```bash
code --version
code agent endpoints --help
code agent ps --help
```

**Não execute `code agent endpoints` sem redirecionamento**: a saída contém
tokens de conexão. Capture-a em arquivo privado fora do repositório:

```bash
(
  set -e
  set -o noclobber
  code agent endpoints > "$SECRETS_DIR/endpoints.private.json"
)
```

Na CLI examinada durante a preparação deste guia, o objeto possui uma propriedade
`endpoints` com a lista de hosts. Mostre apenas o inventário reduzido:

```bash
python3 - <<'PY'
import json
import os
from pathlib import Path

path = Path(os.environ["SECRETS_DIR"]) / "endpoints.private.json"
data = json.loads(path.read_text())
entries = data.get("endpoints") if isinstance(data, dict) else None
if not isinstance(entries, list):
    raise SystemExit("Formato diferente do esperado; nao imprima o documento bruto.")
for index, entry in enumerate(entries):
    print(index, entry.get("type"), entry.get("endpoint", {}).get("type"))
PY
```

Exemplo de saída:

```text
0 standalone tcp
1 editor socket
```

- `tcp`: candidato para o cliente WebSocket do worker; ainda é necessário
  comprovar que hospeda sua sessão.
- `socket`: endpoint Unix do editor. **O worker atual não se conecta a ele**.
- Lista vazia ou sessão ausente: você pode estar consultando outro registro.
  A CLI permite `--user-data-dir`; use somente o diretório efetivamente
  configurado para o host da sessão. Não invente caminhos ou misture tokens.

Não use `--replace`, `kill`, reinício de serviço ou `--new-instance` para tentar
encontrar a conversa. Um host novo não passa a ser dono de uma sessão existente.
Não exponha listener em `0.0.0.0` nem desligue autenticação.

### 6.3 Consultar os chats da sessão por AHP, somente leitura

> Atalho: `dotnet run --project src/Altivy.PocketRelay.Host -- --list-chats` com
> `--Relay:AgentHost:Endpoint` e `--Relay:AgentHost:TokenFile` faz esta consulta
> em .NET e lista sessões e chats. O roteiro abaixo continua valendo como
> verificação independente.

Este exemplo usa **Node com WebSocket nativo**, sem pacote npm. Use uma
instalação já aprovada; o executável Node incluído no VS Code Server também pode
ser usado pelo caminho absoluto. Confira:

```bash
export NODE="/caminho/absoluto/para/node"
"$NODE" -p 'process.version + " WebSocket=" + typeof WebSocket'
```

O resultado precisa conter `WebSocket=function`. Não há instalação de Node
incluída neste procedimento.

No comando abaixo:

1. Troque `0` pelo índice TCP da lista anterior.
2. Troque `ahp-session:/SUBSTITUA` pela referência real da conversa.
3. Execute no mesmo host e usuário do Agent Host.

O exemplo negocia AHP `1.0.0`, como o worker, e faz apenas `initialize` e
`subscribe`. Não envia mensagem, resposta nem aprovação. Se a sessão for
encontrada e os chats forem válidos, grava uma cópia privada do token para uso
do worker. Se `agent-host.token` já existir, ele não será sobrescrito.

```bash
"$NODE" --input-type=module - \
  "$SECRETS_DIR/endpoints.private.json" 0 \
  'ahp-session:/SUBSTITUA' "$SECRETS_DIR/agent-host.token" <<'JS'
import { readFileSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { isIP } from 'node:net';

let socket;
let timer;
try {
  const [inventory, index, session, tokenPath] = process.argv.slice(2);
  if (!session?.startsWith('ahp-session:/') || !/^\d+$/.test(index ?? '')) {
    throw new Error('Informe indice e URI de sessao validos.');
  }
  const entry = JSON.parse(readFileSync(inventory, 'utf8')).endpoints?.[Number(index)];
  const endpoint = entry?.endpoint;
  if (endpoint?.type !== 'tcp') {
    throw new Error('Selecione um endpoint TCP; socket Unix nao e suportado pelo worker.');
  }
  const host = endpoint.host;
  const loopback = host === 'localhost' || host === '::1'
    || (isIP(host) === 4 && host.startsWith('127.'));
  if (!loopback || !Number.isInteger(endpoint.port)
    || endpoint.port < 1 || endpoint.port > 65535
    || typeof entry.connectionToken !== 'string' || !entry.connectionToken) {
    throw new Error('Endpoint sem loopback, porta ou token validos.');
  }
  const address = `ws://${host.includes(':') ? `[${host}]` : host}:${endpoint.port}/`;
  const url = new URL(address);
  url.searchParams.set('tkn', entry.connectionToken);
  const pending = new Map();
  let nextId = 0;
  socket = new WebSocket(url);
  const fail = () => {
    for (const waiter of pending.values()) {
      waiter.reject(new Error('Conexao AHP interrompida.'));
    }
    pending.clear();
  };
  socket.addEventListener('error', fail);
  socket.addEventListener('close', fail);
  socket.addEventListener('message', event => {
    try {
      const message = JSON.parse(event.data);
      const waiter = pending.get(message.id);
      if (!waiter) return;
      pending.delete(message.id);
      if (message.error) {
        waiter.reject(new Error(`AHP recusou a consulta (codigo ${message.error.code}).`));
      } else {
        waiter.resolve(message.result);
      }
    } catch {
      fail();
    }
  });
  const rpc = (method, params) => new Promise((resolve, reject) => {
    const id = ++nextId;
    pending.set(id, { resolve, reject });
    socket.send(JSON.stringify({ jsonrpc: '2.0', id, method, params }));
  });
  timer = setTimeout(() => {
    console.error('Tempo limite AHP; confira o host da sessao. Nenhum token exibido.');
    process.exit(1);
  }, 15000);
  await new Promise((resolve, reject) => {
    socket.addEventListener('open', resolve, { once: true });
    socket.addEventListener('error', () => reject(new Error('Nao foi possivel abrir o WebSocket.')), { once: true });
    socket.addEventListener('close', () => reject(new Error('WebSocket fechado antes da abertura.')), { once: true });
  });
  await rpc('initialize', {
    channel: 'ahp-root://', protocolVersions: ['1.0.0'],
    clientId: randomUUID(),
    clientInfo: { name: 'bridge-readonly-discovery', version: '1.0.0' },
  });
  const result = await rpc('subscribe', { channel: session });
  const state = result?.snapshot?.state;
  if (result?.snapshot?.resource !== session
    || !Array.isArray(state?.chats) || state.chats.length === 0
    || state.chats.some(chat => !chat.resource?.startsWith('ahp-chat:/'))) {
    throw new Error('Snapshot sem catalogo de chats esperado; nao derive IDs por suposicao.');
  }
  writeFileSync(tokenPath, `${entry.connectionToken}\n`, { flag: 'wx', mode: 0o600 });
  console.log('Endpoint para o worker:', address);
  console.log('Chat padrao:', state.defaultChat ?? '(nao informado)');
  for (const chat of state.chats) {
    console.log('Chat:', chat.resource, '| Titulo:', chat.title ?? '(sem titulo)');
  }
  console.log('Token salvo em arquivo privado; valor nao exibido.');
} catch (error) {
  if (error?.code === 'EEXIST') {
    console.error('Arquivo de token ja existe; nada foi sobrescrito.');
  } else {
    console.error('Descoberta falhou. Confira transporte, host, sessao e versao AHP; detalhes sensiveis omitidos.');
  }
  process.exitCode = 1;
} finally {
  clearTimeout(timer);
  socket?.close();
}
JS
```

Copie o endpoint **sem `?tkn=...`** e o `resource` do chat correspondente à sua
conversa. O worker lê o token do arquivo e monta a autenticação internamente.

Se o servidor rejeitar AHP `1.0.0`, a sessão não existir nesse host ou só houver
endpoint Unix, **não há apenas uma configuração faltante**: pare e revise a
compatibilidade/forma de hospedar a sessão. Não se pode prometer anexar esta
conversa a outro host só porque ele está rodando.

O campo `protocolVersion` do inventário não substitui a negociação `initialize`.
O teste efetivo acima é o que verifica a versão usada pelo worker.

### 6.4 Conferir a origem das credenciais

Ao terminar, devem existir arquivos privados com conteúdos distintos:

| Arquivo | Origem |
| --- | --- |
| `correlation.key` | Gerada localmente, 32 bytes aleatórios em Base64 |
| `agent-host.token` | Host que devolveu o snapshot da sessão correta |
| `workflow.url` | Gatilho do Workflow salvo |
| `workflow.bearer` | OAuth para chamar o gatilho autenticado |

Confira somente permissões e existência, não imprima os conteúdos:

```bash
stat -c '%a %n' "$SECRETS_DIR"/correlation.key \
  "$SECRETS_DIR"/agent-host.token "$SECRETS_DIR"/workflow.url \
  "$SECRETS_DIR"/workflow.bearer
```

Esperado: `600`. No modo `url-secret` explicitamente aprovado, o bearer não é
necessário. A cópia do token pode ficar obsoleta se o host for recriado.

## 7. Configurar o worker em DryRun

Faça primeiro uma execução nativa em primeiro plano. Assim, problemas de
protocolo não se misturam com permissões/montagens de container.

Na raiz deste repositório:

```bash
export RELAY_Relay__DryRun=true
export RELAY_Relay__CorrelationKeyFile="$SECRETS_DIR/correlation.key"
export RELAY_Relay__AgentHost__TokenFile="$SECRETS_DIR/agent-host.token"
export RELAY_Relay__AgentHost__Endpoint='ws://127.0.0.1:SUBSTITUA/'
export RELAY_Relay__AgentHost__ChatChannel='ahp-chat:/SUBSTITUA'
export RELAY_Relay__Workflow__WebhookUrlFile="$SECRETS_DIR/workflow.url"
export RELAY_Relay__Workflow__BearerTokenFile="$SECRETS_DIR/workflow.bearer"
export RELAY_Relay__Workflow__AllowedHost='SUBSTITUA_PELO_HOSTNAME'
export RELAY_Relay__Workflow__AuthMode=bearer
export RELAY_Relay__Responder__AllowedObjectId='SUBSTITUA_PELO_GUID'
export RELAY_Relay__Responder__AllowedTenantId='SUBSTITUA_PELO_GUID'

dotnet run --project src/Altivy.PocketRelay.Host
```

Substitua todos os marcadores antes de executar. As variáveis contêm somente
caminhos e configurações não secretas. Preserve o endpoint retornado na etapa 6,
inclusive o host correto, em vez de copiar a porta do exemplo.

Se o `Location` usar outro hostname, configure uma entrada específica na
allowlist, depois de identificar e aprovar esse domínio:

```bash
export RELAY_Relay__Workflow__AllowedPollingHosts__0='HOSTNAME_APROVADO'
```

Não use wildcard nem aprove automaticamente qualquer URL recebida.

### 7.1 Comprovar que é este chat

1. Espere a mensagem de log:
   `Conectado ao Agent Host e inscrito no chat configurado.`
2. No VS Code, use esta conversa e uma tarefa sintética:

   > Para esta prova, não leia nem altere arquivos. Se a ferramenta de pergunta
   > estruturada estiver disponível, peça que eu escolha entre Azul e Verde.
   > Aguarde minha escolha antes de continuar.

3. O host/harness precisa emitir `chat/inputRequested`. Uma frase "Azul ou
   Verde?" na resposta do assistente não prova isso.
4. Confirme no log um pedido `InputRequest` terminado com resultado `DryRun`.
5. Não deve aparecer cartão nem haver resposta enviada ao Agent Host.
6. Finalize a pergunta no VS Code antes de encerrar a prova.

Se não houver evento, verifique chat, harness e ferramenta. Não crie um detector
de perguntas por texto para simular suporte.

Para aprovação de ferramenta, use **uma sessão/tarefa de teste com política que
realmente solicite confirmação**, por exemplo para um comando inofensivo aprovado
por você. Em modo Autopilot ou com ferramentas previamente autorizadas, pode não
haver nenhuma confirmação; pedir ao modelo que "peça permissão" não garante um
evento de protocolo. Não reduza as proteções do host para forçar o cenário.

## 8. Fazer a primeira interação real pelo Teams

Prossiga somente com envio autorizado, dados sintéticos e as verificações
anteriores aprovadas.

1. Encerre o worker em primeiro plano com `Ctrl+C`.
2. Confirme o destino exato no Workflow e se ele está habilitado.
3. Altere a variável e inicie um novo processo:

   ```bash
   export RELAY_Relay__DryRun=false
   dotnet run --project src/Altivy.PocketRelay.Host
   ```

4. Crie **um novo pedido estruturado** na mesma conversa. Um pedido já processado
   em DryRun não deve ser usado como evidência de nova emissão.
5. No histórico do Workflow, confirme a execução e a ação `WaitForCard` aguardando.
6. Confirme visualmente a chegada no chat/canal escolhido.
7. Responda no cartão usando a conta cujo Object ID/Tenant ID foi configurado.
8. Confirme que a execução do Workflow passou pela ação Response.
9. No log do worker, confira o resultado `Accepted`.
10. No VS Code, confirme que **a mesma pergunta** foi resolvida e a mesma conversa
    continuou. Não basta encontrar uma mensagem semelhante em outra sessão.

Se precisar inspecionar HTTP, use somente ferramentas aprovadas que preservem
TLS e guardem a captura em arquivo privado. Não habilite logs completos de
headers/bodies nem exponha `Location`: ele pode conter credenciais na query.

### O que precisa ser observado para dizer que funcionou

| Etapa | Evidência necessária |
| --- | --- |
| Worker ligado à sessão | Snapshot/chat correto e pedido sintético observado |
| Trigger aceitou | POST `202` com `Location` válido e aprovado |
| Cartão entregue | Visualização no destino Teams exato |
| Pessoa respondeu | Saída do conector com `responder` e `data` |
| Retorno consultável | GET final `200`, JSON objeto no contrato exigido |
| Host aceitou | Resultado `Accepted`, após eco sem rejeição |
| Continuidade | Mesmo pedido resolvido no mesmo chat do VS Code |

Não envie o mesmo POST repetidamente se houver timeout: o cartão pode ter sido
publicado mesmo sem confirmação do cliente. Verifique o histórico primeiro.

## 9. Depois da prova nativa: Podman ou Docker

A instalação em container está no [README](../README.md#instalação-com-container). Em resumo:
toda a configuração vem do mesmo `relay.env` usado aqui (montado como `env_file`), e o `.env`
do compose só tem caminhos e UID/GID (veja [.env.example](../.env.example)):

```bash
podman compose -f compose.yaml -f compose.podman.yaml up -d --build   # Podman rootless
docker compose up -d --build                                          # Docker
```

O container usa a rede do host, porque o Agent Host só aceita loopback. Não execute duas
instâncias do Relay ao mesmo tempo (container, serviço nativo ou `dotnet run`): elas
disputariam o mesmo cartão de composição e publicariam pedidos em dobro.

Fechar o VS Code só deve ser testado **depois** desse ciclo. A continuidade
depende do processo e autenticação do Agent Host permanecerem disponíveis;
ferramentas contribuídas pelo editor podem parar quando ele desconecta.

## 10. Diagnóstico rápido

| Sintoma | O que verificar |
| --- | --- |
| Não aparece Workflows | Aplicativo, licença e política do tenant |
| Chat consigo mesmo não é aceito | Capacidade real da ação; não trocar o destino silenciosamente |
| Response não salva com o trigger Teams | Incompatibilidade a resolver; não há workaround de configuração garantido |
| `401`/`403` no POST | Conta, tenant, audience, expiração e lista de chamadores |
| `AcceptedWithoutReturn` / `DeliveryUnavailable` | Ausência de `202 + Location` utilizável, host não permitido ou falha HTTP |
| `Forbidden` | `responder` real não corresponde aos GUIDs configurados |
| `Invalid` | JSON, token, decisão ou tipo de resposta incompatível |
| `RuntimeRequestGone` | Pedido resolvido/cancelado em outro cliente |
| `Unconfirmed` | Ação enviada, mas sem eco confirmado; reconciliar no host antes de repetir |
| Só há endpoint Unix | Transporte não suportado pelo worker atual |
| Snapshot não encontra esta sessão | Host/registro errado; não derive o chat pelo UUID da sessão |
| Nenhum pedido observado | Chat errado, DryRun sem evento, harness sem capacidade ou aprovação automática |
| Recusa de arquivo de secret | Caminho absoluto, arquivo não vazio, dono e permissão `600` |

Quando encerrar uma prova, pare somente a instância de worker que você iniciou.
Não pare o Agent Host compartilhado. Remova a cópia temporária
`endpoints.private.json` quando ela não for mais necessária; não apague os
secrets ativos nem estado persistente da sessão.

## 11. Referências e estado de validação

Este guia foi preparado em 19/11/2026, conferindo os contratos do repositório,
a ajuda da CLI disponível e as fontes abaixo. Não houve criação de Workflow,
login em seu nome, chamada ao Teams nem resposta enviada à sessão real.
Foram verificadas a sintaxe dos exemplos Bash/Python/JavaScript, a estrutura JSON
e os links locais. O exemplo de descoberta também foi exercitado com sete
cenários simulados: sucesso, sessão diferente, catálogo vazio, versão rejeitada,
socket Unix, endereço não loopback e preservação de token já existente.
Os exemplos de descoberta destinam-se à versão do contrato descrita; falhas de
formato/negociação são bloqueios explícitos, não motivo para adivinhar IDs.

- [Microsoft: criar webhook com Workflows](https://learn.microsoft.com/en-us/microsoftteams/platform/webhooks-and-connectors/how-to/add-incoming-webhook).
- [Microsoft: gatilho e ações do conector Teams](https://learn.microsoft.com/en-us/connectors/teams/).
- [Microsoft: OAuth de gatilhos HTTP, referenciado pelo gatilho Teams](https://learn.microsoft.com/en-us/power-automate/oauth-authentication).
- [Microsoft: padrão de resposta assíncrona](https://learn.microsoft.com/en-us/power-automate/guidance/coding-guidelines/asychronous-flow-pattern).
- [VS Code: arquitetura do Agent Host](https://code.visualstudio.com/docs/agents/concepts/agent-host).
- [VS Code: esquema de endpoints da revisão consultada](https://github.com/microsoft/vscode/blob/69047191fc427f2f92828279aae1d90d8eeda7ab/src/vs/platform/agentHost/common/agentHostEndpointRegistry.ts).
- [VS Code: catálogo de chats da sessão na revisão consultada](https://github.com/microsoft/vscode/blob/69047191fc427f2f92828279aae1d90d8eeda7ab/src/vs/platform/agentHost/common/state/protocol/channels-session/state.ts).
- [Cliente do Workflow](../src/Altivy.PocketRelay.Channels.Teams/WorkflowWebhookClient.cs).
- [Conexão e assinatura do worker](../src/Altivy.PocketRelay.Agents.AgentHost/AgentHostWorker.cs).
