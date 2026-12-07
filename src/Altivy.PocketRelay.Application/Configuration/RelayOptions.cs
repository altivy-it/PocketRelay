namespace Altivy.PocketRelay.Application.Configuration;

/// <summary>
/// Configuracao do adaptador que publica pedidos pendentes da sessao nativa do Agent Host
/// em um Workflow do Teams e devolve a resposta validada ao mesmo pedido.
/// Valores sensiveis sao sempre lidos de arquivos privados, nunca da configuracao em texto.
/// </summary>
internal sealed class RelayOptions
{
    public const string SectionName = "Relay";

    public AgentHostOptions AgentHost { get; set; } = new();

    /// <summary>Configuracao comum as fontes <c>claude-code</c>.</summary>
    public ClaudeCodeOptions ClaudeCode { get; set; } = new();

    /// <summary>Configuração comum aos agentes <c>acp</c> (Agent Client Protocol).</summary>
    public AcpOptions Acp { get; set; } = new();

    /// <summary>Hooks das sessões do agente abertas no terminal (fonte <c>claude-hooks</c>).</summary>
    public HookOptions Hooks { get; set; } = new();

    /// <summary>Quem pode usar o Relay pelos canais, além de <see cref="Responder"/>.</summary>
    public IdentityOptions Identity { get; set; } = new();

    public WorkflowOptions Workflow { get; set; } = new();

    public ResponderOptions Responder { get; set; } = new();

    /// <summary>
    /// Agentes (conectores de agente). Vazio, e sem <see cref="Sources"/>, equivale a um unico
    /// agente <c>agent-host</c> chamado <c>vscode</c>, que usa a secao <see cref="AgentHost"/>.
    /// </summary>
    public IList<SourceOptions> Agents { get; set; } = [];

    /// <summary>Nome antigo de <see cref="Agents"/> (fase 1), lido enquanto durar a transicao.</summary>
    public IList<SourceOptions> Sources { get; set; } = [];

    /// <summary>Canais de mensagens. Vazio equivale ao canal <c>teams</c> do tipo <c>teams-workflow</c>.</summary>
    public IList<ChannelOptions> Channels { get; set; } = [];

    /// <summary>Arquivo privado com a chave HMAC (minimo de 32 bytes) usada na referencia opaca do cartao.</summary>
    public string CorrelationKeyFile { get; set; } = string.Empty;

    public TimeSpan RequestTimeToLive { get; set; } = TimeSpan.FromMinutes(15);

    public CardOptions Cards { get; set; } = new();

    public PersistenceOptions Persistence { get; set; } = new();

    public SessionOptions Sessions { get; set; } = new();

    /// <summary>Estado de saúde gravado para o <c>--health</c>, o healthcheck e o watchdog do systemd.</summary>
    public HealthOptions Health { get; set; } = new();

    /// <summary>Arquivo de log do serviço nativo: permissão e rotação por tamanho.</summary>
    public LogOptions Logs { get; set; } = new();

    /// <summary>
    /// Quando verdadeiro (padrao), observa e registra pedidos sem publicar no Teams.
    /// O envio real exige <c>false</c> explicito na configuracao.
    /// </summary>
    public bool DryRun { get; set; } = true;

    /// <summary>Agentes efetivos: <see cref="Agents"/>, ou o nome antigo <see cref="Sources"/>, ou o agente <c>agent-host</c> padrao.</summary>
    public IReadOnlyList<SourceOptions> EffectiveAgents() =>
        Agents.Count > 0 ? [.. Agents]
        : Sources.Count > 0 ? [.. Sources]
        : [new SourceOptions { Name = SourceOptions.DefaultAgentHostName, Type = SourceTypes.AgentHost }];

    /// <summary>Indica que a configuracao ainda usa o nome antigo <c>Relay:Sources</c>.</summary>
    public bool UsesLegacySources => Agents.Count == 0 && Sources.Count > 0;

    /// <summary>Agente <c>agent-host</c> habilitado, se houver.</summary>
    public SourceOptions? AgentHostSource() =>
        EffectiveAgents().FirstOrDefault(source => source.Enabled && string.Equals(source.Type, SourceTypes.AgentHost, StringComparison.Ordinal));

    /// <summary>Canais efetivos: os configurados ou, sem configuracao, o canal <c>teams</c>.</summary>
    public IReadOnlyList<ChannelOptions> EffectiveChannels() =>
        Channels.Count > 0 ? [.. Channels] : [new ChannelOptions { Name = ChannelOptions.DefaultTeamsName, Type = ChannelTypes.TeamsWorkflow }];

    /// <summary>Canal <c>teams-workflow</c> habilitado, se houver.</summary>
    public ChannelOptions? TeamsChannel() =>
        EffectiveChannels().FirstOrDefault(channel => channel.Enabled && string.Equals(channel.Type, ChannelTypes.TeamsWorkflow, StringComparison.Ordinal));
}

/// <summary>Montagem dos cartoes: conteudo sempre completo, dividido por tamanho quando necessario.</summary>
internal sealed class CardOptions
{
    /// <summary>Tamanho maximo de cada payload enviado ao Workflow, em bytes UTF-8 (limite do Teams ~28 KB).</summary>
    public int MaxCardBytes { get; set; } = 26_000;

    /// <summary>
    /// Divide conteudo maior que <see cref="MaxCardBytes"/> em cartoes informativos numerados antes do
    /// cartao com os botoes. Exige o ramo <c>relay.kind = info</c> no Workflow; desligado, o pedido
    /// grande nao e publicado.
    /// </summary>
    public bool Continuation { get; set; }
}

/// <summary>Sessoes remotas criadas pelo canal (<c>/nova</c>).</summary>
internal sealed class SessionOptions
{
    /// <summary>Agente usado por <c>/nova</c> sem agente explicito; vazio usa o primeiro agente conversacional.</summary>
    public string DefaultAgent { get; set; } = string.Empty;

    /// <summary>
    /// Pastas (absolutas) dentro das quais sessoes podem ser criadas. Vazio permite somente o HOME do
    /// usuario. Caminhos relativos em <c>/nova</c> partem da primeira pasta.
    /// </summary>
    public IList<string> AllowedRoots { get; set; } = [];

    /// <summary>Pastas permitidas efetivas, normalizadas.</summary>
    public IReadOnlyList<string> EffectiveRoots() =>
        [.. (AllowedRoots.Count > 0 ? AllowedRoots : [Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)])
            .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))];
}

/// <summary>Armazenamento local de sessoes e vinculos.</summary>
internal sealed class PersistenceOptions
{
    /// <summary>
    /// Caminho absoluto do banco SQLite. Vazio usa <c>$XDG_DATA_HOME/pocketrelay/pocketrelay.db</c>
    /// (ou <c>~/.local/share/pocketrelay/pocketrelay.db</c>). Pasta <c>0700</c> e arquivo <c>0600</c>.
    /// </summary>
    public string DatabaseFile { get; set; } = string.Empty;

    /// <summary>Caminho efetivo do banco.</summary>
    public string ResolveDatabaseFile()
    {
        if (!string.IsNullOrWhiteSpace(DatabaseFile))
            return DatabaseFile;

        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataHome) || !Path.IsPathRooted(dataHome))
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");

        return Path.Combine(dataHome, "pocketrelay", "pocketrelay.db");
    }
}

/// <summary>
/// Estado de saúde (S7-01): a cada <see cref="Interval"/> o Relay confere o banco e grava em
/// <see cref="File"/> o estado dos componentes; o <c>--health</c> lê esse arquivo.
/// </summary>
internal sealed class HealthOptions
{
    public const string FileVariable = "RELAY_Relay__Health__File";

    /// <summary>Caminho absoluto; vazio usa <c>$XDG_STATE_HOME/pocketrelay/health.json</c> (ou <c>~/.local/state/...</c>).</summary>
    public string File { get; set; } = string.Empty;

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    public string ResolveFile() => string.IsNullOrWhiteSpace(File) ? DefaultFile() : File;

    /// <summary>Caminho padrão, o mesmo calculado pelo <c>--health</c> sem configuração.</summary>
    public static string DefaultFile()
    {
        var stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrWhiteSpace(stateHome) || !Path.IsPathRooted(stateHome))
            stateHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");

        return Path.Combine(stateHome, "pocketrelay", "health.json");
    }
}

/// <summary>
/// Arquivo em que o systemd grava a saída do Relay (<c>StandardOutput=append:</c>). O Relay mantém o
/// arquivo com <c>0600</c> e, acima de <see cref="MaxBytes"/>, copia para <c>.1</c> (até
/// <see cref="Keep"/> cópias) e zera o original, que o systemd continua a usar.
/// </summary>
internal sealed class LogOptions
{
    /// <summary>Liga a rotação (padrão).</summary>
    public bool Rotate { get; set; } = true;

    /// <summary>Caminho absoluto; vazio usa o arquivo para onde vai a saída padrão, se for um arquivo.</summary>
    public string File { get; set; } = string.Empty;

    public long MaxBytes { get; set; } = 10 * 1024 * 1024;

    public int Keep { get; set; } = 3;
}

/// <summary>Uma fonte de pedidos, ligada ou desligada por configuracao.</summary>
internal sealed class SourceOptions
{
    public const string DefaultAgentHostName = "vscode";

    /// <summary>Nome unico (letras minusculas, numeros e hifen); aparece no cartao e na correlacao.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Um dos <see cref="SourceTypes"/>.</summary>
    public string Type { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Comando do agente <c>acp</c>, separado por espaços e executado sem shell (padrão
    /// <see cref="AcpOptions.DefaultCommand"/>). Ignorado pelos outros tipos.
    /// </summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>Executável e argumentos de <see cref="Command"/>, ou o padrão do ACP.</summary>
    public IReadOnlyList<string> CommandLine() =>
        (string.IsNullOrWhiteSpace(Command) ? AcpOptions.DefaultCommand : Command)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Um canal de mensagens, ligado ou desligado por configuracao.</summary>
internal sealed class ChannelOptions
{
    public const string DefaultTeamsName = "teams";

    /// <summary>Nome unico (letras minusculas, numeros e hifen); fica nos vinculos conversa-sessao.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Um dos <see cref="ChannelTypes"/>.</summary>
    public string Type { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;
}

/// <summary>Tipos de canal conhecidos.</summary>
internal static class ChannelTypes
{
    public const string TeamsWorkflow = "teams-workflow";
    public const string Telegram = "telegram";
    public const string Slack = "slack";
    public const string WhatsApp = "whatsapp";

    public static IReadOnlyList<string> Known { get; } = [TeamsWorkflow, Telegram, Slack, WhatsApp];

    /// <summary>Tipos com implementacao nesta versao.</summary>
    public static IReadOnlyList<string> Implemented { get; } = [TeamsWorkflow];
}

/// <summary>Tipos de fonte conhecidos.</summary>
internal static class SourceTypes
{
    public const string AgentHost = "agent-host";
    public const string ClaudeCode = "claude-code";
    public const string CopilotCli = "copilot-cli";
    public const string CodexCli = "codex-cli";
    public const string ClaudeHooks = "claude-hooks";
    public const string Acp = "acp";

    public static IReadOnlyList<string> Known { get; } = [AgentHost, ClaudeCode, ClaudeHooks, Acp, CopilotCli, CodexCli];

    /// <summary>Tipos com implementacao nesta versao.</summary>
    public static IReadOnlyList<string> Implemented { get; } = [AgentHost, ClaudeCode, ClaudeHooks, Acp];
}

/// <summary>
/// Sessoes do Claude Code conduzidas pelo Relay: um processo <c>claude -p</c> por sessao, com
/// protocolo stream-json e pedidos de permissao respondidos pelo canal (nunca aprovados sozinhos).
/// </summary>
internal sealed class ClaudeCodeOptions
{
    /// <summary>Executavel do Claude Code (nome no PATH ou caminho absoluto).</summary>
    public string Executable { get; set; } = "claude";

    /// <summary>Modelo (<c>--model</c>); vazio usa o padrao do CLI.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Origens de configuracao lidas pelo CLI (<c>--setting-sources</c>). O padrao <c>project</c>
    /// ignora regras de permissao do usuario, para que os pedidos cheguem ao canal.
    /// </summary>
    public string SettingSources { get; set; } = "project";

    /// <summary>Prazo para o processo responder ao <c>initialize</c>.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Prazo para o processo sair apos fechar a entrada; depois disso e encerrado.</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>Pareamento de identidades por código exibido no host (<c>--pair</c> e <c>/parear</c>).</summary>
internal sealed class IdentityOptions
{
    /// <summary>Permite parear novas identidades; <see langword="false"/> aceita somente as configuradas e já pareadas.</summary>
    public bool Pairing { get; set; } = true;

    /// <summary>Validade de cada código de pareamento.</summary>
    public TimeSpan PairingCodeTimeToLive { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Socket Unix em que o cliente <c>pocket-relay-hook</c> (chamado pelos hooks do Claude Code)
/// entrega avisos e pedidos de permissão das sessões abertas no terminal.
/// </summary>
internal sealed class HookOptions
{
    /// <summary>Caminho absoluto do socket; vazio usa <c>$XDG_RUNTIME_DIR/pocketrelay/hooks.sock</c>.</summary>
    public string SocketPath { get; set; } = string.Empty;

    /// <summary>Caminho efetivo, o mesmo calculado pelo cliente do hook.</summary>
    public string ResolveSocketPath() => string.IsNullOrWhiteSpace(SocketPath) ? DefaultSocketPath() : SocketPath;

    /// <summary><c>$XDG_RUNTIME_DIR/pocketrelay/hooks.sock</c> ou, sem ele, <c>~/.local/state/pocketrelay/hooks.sock</c>.</summary>
    public static string DefaultSocketPath()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var root = !string.IsNullOrWhiteSpace(runtime) && Path.IsPathRooted(runtime)
            ? runtime
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return Path.Combine(root, "pocketrelay", "hooks.sock");
    }
}

/// <summary>
/// Agentes ACP (Agent Client Protocol, JSON-RPC por stdio), como o Copilot CLI com <c>--acp</c>:
/// um processo por sessão, permissões respondidas pelo canal.
/// </summary>
internal sealed class AcpOptions
{
    public const string DefaultCommand = "copilot --acp";

    /// <summary>Prazo para o processo responder ao <c>initialize</c> e criar ou carregar a sessão.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Prazo para o processo sair após fechar a entrada; depois disso é encerrado.</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

internal sealed class AgentHostOptions
{
    /// <summary>Endpoint WebSocket do Agent Host; somente loopback e aceito.</summary>
    public string Endpoint { get; set; } = string.Empty;

    /// <summary>Arquivo privado com o token de conexao do Agent Host.</summary>
    public string TokenFile { get; set; } = string.Empty;

    /// <summary>
    /// Chat fixo observado para aprovações, no formato <c>ahp-chat:/&lt;id&gt;</c>. Opcional: os chats
    /// conduzidos pelo canal são escolhidos com <c>/chats</c> e <c>/conectar</c>.
    /// </summary>
    public string ChatChannel { get; set; } = string.Empty;

    public TimeSpan EchoTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);
}

internal sealed class WorkflowOptions
{
    /// <summary>Arquivo privado com a URL do trigger do Workflow (a URL e tratada como secret).</summary>
    public string WebhookUrlFile { get; set; } = string.Empty;

    /// <summary>Hostname exato aprovado para o trigger.</summary>
    public string AllowedHost { get; set; } = string.Empty;

    /// <summary>Hostnames aprovados para a URL de acompanhamento devolvida pela resposta assincrona.</summary>
    public IList<string> AllowedPollingHosts { get; set; } = [];

    /// <summary><c>bearer</c> ou <c>url-secret</c> (somente para trigger <c>Anyone</c> aprovado).</summary>
    public string AuthMode { get; set; } = WorkflowAuthModes.Bearer;

    /// <summary>Arquivo privado com o bearer token obtido por fluxo autorizado.</summary>
    public string BearerTokenFile { get; set; } = string.Empty;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// O Workflow tem o ramo <c>relay.kind = info</c> (tutorial, etapa 4.4). Sem ele, avisos e
    /// continuacoes nao sao enviados: cada um ficaria esperando um clique que nunca vem.
    /// </summary>
    public bool InfoBranch { get; set; }

    /// <summary>Mantem um cartao de composicao aberto para mensagens e comandos pelo Teams.</summary>
    public bool Composer { get; set; }

    /// <summary>Tempo de espera de cada cartao de composicao; depois disso um novo e publicado.</summary>
    public TimeSpan ComposerTimeToLive { get; set; } = TimeSpan.FromHours(24);
}

internal sealed class ResponderOptions
{
    /// <summary>Object ID Entra do unico respondente autorizado.</summary>
    public string AllowedObjectId { get; set; } = string.Empty;

    /// <summary>Tenant ID Entra do respondente autorizado.</summary>
    public string AllowedTenantId { get; set; } = string.Empty;
}

internal static class WorkflowAuthModes
{
    public const string Bearer = "bearer";
    public const string UrlSecret = "url-secret";
}
