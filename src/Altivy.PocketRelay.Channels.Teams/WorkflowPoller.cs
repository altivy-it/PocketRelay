using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Configuration;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Channels.Teams;

internal enum WorkflowWaitStatus
{
    Completed = 1,
    Expired = 2,
    NoLongerPending = 3,
    Failed = 4,
}

/// <summary>Resultado da espera pela acao Response do Workflow.</summary>
/// <param name="Status">Como a espera terminou.</param>
/// <param name="Body">Corpo devolvido pela acao Response, quando <see cref="WorkflowWaitStatus.Completed"/>.</param>
internal sealed record WorkflowWait(WorkflowWaitStatus Status, string? Body);

/// <summary>
/// Envio ao trigger e espera pela resposta assincrona do Workflow (<c>202</c> + <c>Location</c>),
/// com respeito ao <c>Retry-After</c> e tolerancia a falhas de transporte. Comum a pedidos e ao
/// cartao de composicao.
/// </summary>
internal sealed partial class WorkflowPoller(
    IWorkflowWebhookClient webhook,
    TimeProvider timeProvider,
    IOptions<RelayOptions> options,
    ILogger<WorkflowPoller> logger)
{
    private static readonly TimeSpan s_maxRetryAfter = TimeSpan.FromMinutes(1);
    private readonly WorkflowOptions _workflow = options.Value.Workflow;
    private readonly ILogger<WorkflowPoller> _logger = logger;
    private long _lastPostedTicks;

    /// <summary>Momento do ultimo envio aceito ao Workflow (avisos, pedidos e composicao).</summary>
    public DateTimeOffset LastPostedAt => new(Interlocked.Read(ref _lastPostedTicks), TimeSpan.Zero);

    /// <summary>Envia o payload; <see langword="null"/> em falha de transporte (ja registrada).</summary>
    public async Task<WebhookDelivery?> TryPostAsync(JsonObject payload, CancellationToken cancellationToken)
    {
        try
        {
            var delivery = await webhook.PostAsync(payload, cancellationToken);
            _ = Interlocked.Exchange(ref _lastPostedTicks, timeProvider.GetUtcNow().UtcTicks);
            return delivery;
        }
        catch (Exception exception) when (IsTransportFailure(exception, cancellationToken))
        {
            LogTransportFailure(exception.GetType().Name);
            return null;
        }
    }

    /// <summary>Consulta <paramref name="location"/> ate a resposta, o prazo ou o pedido deixar de estar pendente.</summary>
    /// <param name="location">URL de acompanhamento validada.</param>
    /// <param name="until">Prazo da espera.</param>
    /// <param name="isStillPending">Consultado antes de cada tentativa.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>Resultado da espera.</returns>
    public Task<WorkflowWait> WaitAsync(Uri location, DateTimeOffset until, Func<bool> isStillPending, CancellationToken cancellationToken) =>
        WaitAsync(location, until, _ => Task.FromResult(isStillPending()), cancellationToken);

    /// <summary>Como a outra sobrecarga, com a verificação de pendência assíncrona (ex.: consulta ao banco).</summary>
    public async Task<WorkflowWait> WaitAsync(Uri location, DateTimeOffset until, Func<CancellationToken, Task<bool>> isStillPending, CancellationToken cancellationToken)
    {
        var delay = _workflow.PollInterval;
        while (timeProvider.GetUtcNow() < until)
        {
            await Task.Delay(delay, timeProvider, cancellationToken);
            if (!await isStillPending(cancellationToken))
                return new WorkflowWait(WorkflowWaitStatus.NoLongerPending, null);

            var poll = await TryPollAsync(location, cancellationToken);
            delay = NextDelay(poll?.RetryAfter);
            if (poll is null || poll.Status == WorkflowPollStatus.Running)
                continue;

            return poll.Status == WorkflowPollStatus.Completed
                ? new WorkflowWait(WorkflowWaitStatus.Completed, poll.Body)
                : new WorkflowWait(WorkflowWaitStatus.Failed, null);
        }

        return new WorkflowWait(WorkflowWaitStatus.Expired, null);
    }

    private async Task<WorkflowPollResult?> TryPollAsync(Uri location, CancellationToken cancellationToken)
    {
        try
        {
            return await webhook.PollAsync(location, cancellationToken);
        }
        catch (Exception exception) when (IsTransportFailure(exception, cancellationToken))
        {
            LogTransportFailure(exception.GetType().Name);
            return null;
        }
    }

    private TimeSpan NextDelay(TimeSpan? retryAfter)
    {
        if (retryAfter is not { } value || value <= _workflow.PollInterval)
            return _workflow.PollInterval;

        return value > s_maxRetryAfter ? s_maxRetryAfter : value;
    }

    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or InvalidOperationException or IOException
        || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    [LoggerMessage(EventId = 2103, Level = LogLevel.Warning, Message = "Falha de transporte com o Workflow: {ExceptionType}.")]
    private partial void LogTransportFailure(string exceptionType);
}
