using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Application.Sessions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Channels.Teams;

internal enum ComposerCycle
{
    Received = 1,
    Ignored = 2,
    Expired = 3,
    Failed = 4,

    /// <summary>O cartão aberto foi descartado (<c>/novo-cartao</c> ou <c>--novo-cartao</c>); publica outro já.</summary>
    Discarded = 5,
}

/// <summary>
/// Mantem um cartao de composicao aberto no Teams (<c>Workflow:Composer=true</c>). Cada resposta vira uma
/// <see cref="ChannelInput"/> para o roteador; o novo cartao so e publicado quando a conversa sossega
/// (fim do turno ou silencio prolongado), para ficar sempre por ultimo no chat. A URL de acompanhamento
/// e o token ficam no estado do canal, para retomar o mesmo cartao apos reinicio.
/// </summary>
internal sealed partial class TeamsComposerService(
    IAdaptiveCardBuilder cardBuilder,
    WorkflowPoller poller,
    IChannelInputQueue inputs,
    IChannelStateStore state,
    ISessionStore sessions,
    IPresenceState presence,
    TimeProvider timeProvider,
    IOptions<RelayOptions> options,
    ILogger<TeamsComposerService> logger,
    IHealthReporter? health = null) : BackgroundService
{
    internal const string StateKey = "composer";
    internal const string HealthComponent = "teams";
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromMinutes(1);

    private readonly RelayOptions _options = options.Value;
    private readonly string _channel = TeamsChannelConnector.ResolveName(options.Value);

    /// <summary>Intervalo entre verificacoes de silencio.</summary>
    internal TimeSpan SettleTick { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Silencio exigido com a sessao parada (resposta a comando ou turno concluido).</summary>
    internal TimeSpan IdleQuiet { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Silencio exigido com o agente trabalhando (ex.: aguardando aprovacao), para ainda permitir /parar.</summary>
    internal TimeSpan BusyQuiet { get; init; } = TimeSpan.FromSeconds(20);
    private readonly ILogger<TeamsComposerService> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.DryRun || !_options.Workflow.Composer || _options.TeamsChannel() is null)
        {
            LogDisabled(_options.DryRun);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            switch (await RunCycleAsync(stoppingToken))
            {
                case ComposerCycle.Failed:
                    await Task.Delay(s_retryDelay, timeProvider, stoppingToken);
                    break;
                case ComposerCycle.Received:
                    await WaitForQuietAsync(stoppingToken);
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>Retoma o cartao aberto (ou publica um novo), espera a resposta e a entrega ao roteador.</summary>
    internal async Task<ComposerCycle> RunCycleAsync(CancellationToken cancellationToken)
    {
        var open = await LoadAsync(cancellationToken) ?? await PostAsync(cancellationToken);
        if (open is null)
        {
            health?.Report(HealthComponent, HealthState.Degraded, "o Workflow do Teams não aceitou o cartão de composição; nova tentativa em 1 min");
            return ComposerCycle.Failed;
        }

        health?.Report(HealthComponent, HealthState.Healthy, "cartão de composição aberto no Teams");

        // Antes de cada consulta, confere que este ainda é o cartão registrado: se o registro foi
        // descartado ou trocado, para de esperar por ele e publica um novo.
        var wait = await poller.WaitAsync(open.Location, open.ExpiresAt, token => IsCurrentAsync(open, token), cancellationToken);
        if (await IsCurrentAsync(open, cancellationToken))
            await state.DeleteStateAsync(_channel, StateKey, cancellationToken);

        return wait.Status switch
        {
            WorkflowWaitStatus.Completed => await DeliverAsync(open, wait.Body!, cancellationToken),
            WorkflowWaitStatus.Expired => ComposerCycle.Expired,
            WorkflowWaitStatus.NoLongerPending => LogDiscarded(),
            _ => ReportWaitFailed(),
        };
    }

    /// <summary>
    /// Descarta o cartão aberto registrado: o serviço em execução para de esperar por ele na próxima
    /// consulta e publica um novo no fim da conversa. Usado por <c>/novo-cartao</c> e <c>--novo-cartao</c>.
    /// </summary>
    internal static Task DiscardAsync(IChannelStateStore state, string channel, CancellationToken cancellationToken) =>
        state.DeleteStateAsync(channel, StateKey, cancellationToken);

    private async Task<bool> IsCurrentAsync(OpenComposer open, CancellationToken cancellationToken) =>
        await state.GetStateAsync(_channel, StateKey, cancellationToken) is { } saved && OpenComposer.FromJson(saved)?.Token == open.Token;

    private ComposerCycle ReportWaitFailed()
    {
        health?.Report(HealthComponent, HealthState.Degraded, "falha ao consultar a resposta do cartão no Workflow do Teams; nova tentativa em 1 min");
        return ComposerCycle.Failed;
    }

    private ComposerCycle LogDiscarded()
    {
        LogCardDiscarded();
        return ComposerCycle.Discarded;
    }

    /// <summary>
    /// Espera a conversa sossegar antes do proximo cartao: <see cref="IdleQuiet"/> sem envios com a sessao
    /// parada, ou <see cref="BusyQuiet"/> com o agente trabalhando.
    /// </summary>
    internal async Task WaitForQuietAsync(CancellationToken cancellationToken)
    {
        var since = timeProvider.GetUtcNow();
        while (true)
        {
            await Task.Delay(SettleTick, timeProvider, cancellationToken);
            var binding = await sessions.GetBindingAsync(_channel, TeamsChannelConnector.ConversationId, cancellationToken);
            var active = binding is null ? null : await sessions.GetAsync(binding.SessionId, cancellationToken);
            var lastActivity = poller.LastPostedAt > since ? poller.LastPostedAt : since;
            var required = active?.Status == SessionStatus.Busy ? BusyQuiet : IdleQuiet;
            if (timeProvider.GetUtcNow() - lastActivity >= required)
                return;
        }
    }

    /// <summary>Texto da resposta: o campo digitado (Enviar) ou o comando do atalho; <see langword="null"/> se invalida.</summary>
    internal static string? ReadText(ChannelReply reply, string expectedToken)
    {
        var token = JsonReader.GetString(reply.Data, ComposerKeys.Token);
        if (token is null || !CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(token), System.Text.Encoding.UTF8.GetBytes(expectedToken)))
            return null;

        return reply.Decision switch
        {
            ComposerDecisions.Send => JsonReader.GetString(reply.Data, ComposerKeys.Message) is { } text && text.Trim().Length > 0 ? text : null,
            ComposerDecisions.Shortcut => JsonReader.GetString(reply.Data, ComposerKeys.Command) is { } command
                && ComposerDecisions.Shortcuts.Any(shortcut => shortcut.Command == command) ? command : null,
            _ => null,
        };
    }

    private async Task<ComposerCycle> DeliverAsync(OpenComposer open, string body, CancellationToken cancellationToken)
    {
        if (!TeamsChannelConnector.TryParseReply(body, _channel, out var reply)
            || ReadText(reply, open.Token) is not { } text)
        {
            LogIgnored();
            return ComposerCycle.Ignored;
        }

        await inputs.EnqueueAsync(
            new ChannelInput(_channel, TeamsChannelConnector.ConversationId, reply.Responder, text, timeProvider.GetUtcNow()),
            cancellationToken);
        return ComposerCycle.Received;
    }

    private async Task<OpenComposer?> PostAsync(CancellationToken cancellationToken)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var expiresAt = timeProvider.GetUtcNow().Add(_options.Workflow.ComposerTimeToLive);
        var binding = await sessions.GetBindingAsync(_channel, TeamsChannelConnector.ConversationId, cancellationToken);
        var active = binding is null ? null : await sessions.GetAsync(binding.SessionId, cancellationToken);

        var delivery = await poller.TryPostAsync(cardBuilder.BuildComposer(token, active, expiresAt, await presence.IsAwayAsync(cancellationToken)), cancellationToken);
        if (delivery?.Status != WebhookDeliveryStatus.AwaitingResponse || delivery.StatusLocation is null)
        {
            LogPostFailed(delivery?.Status, delivery?.HttpStatus ?? 0);
            return null;
        }

        var open = new OpenComposer(delivery.StatusLocation, token, expiresAt);
        await state.SetStateAsync(_channel, StateKey, open.ToJson(), cancellationToken);
        return open;
    }

    private async Task<OpenComposer?> LoadAsync(CancellationToken cancellationToken)
    {
        var saved = await state.GetStateAsync(_channel, StateKey, cancellationToken);
        var open = saved is null ? null : OpenComposer.FromJson(saved);
        if (open is not null && open.ExpiresAt > timeProvider.GetUtcNow())
            return open;

        if (saved is not null)
            await state.DeleteStateAsync(_channel, StateKey, cancellationToken);

        return null;
    }

    [LoggerMessage(EventId = 2301, Level = LogLevel.Information, Message = "Cartao de composicao desligado (DryRun={DryRun} ou Workflow:Composer=false).")]
    private partial void LogDisabled(bool dryRun);

    [LoggerMessage(EventId = 2302, Level = LogLevel.Warning, Message = "Cartao de composicao nao publicado: {Status} (HTTP {HttpStatus}).")]
    private partial void LogPostFailed(WebhookDeliveryStatus? status, int httpStatus);

    [LoggerMessage(EventId = 2304, Level = LogLevel.Information, Message = "Cartao de composicao aberto descartado; publicando um novo.")]
    private partial void LogCardDiscarded();

    [LoggerMessage(EventId = 2303, Level = LogLevel.Warning, Message = "Resposta do cartao de composicao ignorada (fora do contrato, token diferente ou vazia).")]
    private partial void LogIgnored();
}

/// <summary>Cartao de composicao aberto: URL de acompanhamento, token e prazo.</summary>
internal sealed record OpenComposer(Uri Location, string Token, DateTimeOffset ExpiresAt)
{
    public string ToJson() =>
        new JsonObject { ["location"] = Location.ToString(), ["token"] = Token, ["expiresAt"] = ExpiresAt }.ToJsonString();

    public static OpenComposer? FromJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return Uri.TryCreate(JsonReader.GetString(root, "location"), UriKind.Absolute, out var location)
                && JsonReader.GetString(root, "token") is { Length: > 0 } token
                && root.TryGetProperty("expiresAt", out var expires) && expires.TryGetDateTimeOffset(out var expiresAt)
                    ? new OpenComposer(location, token, expiresAt)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
