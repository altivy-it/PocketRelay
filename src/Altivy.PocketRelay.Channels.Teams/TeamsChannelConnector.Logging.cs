namespace Altivy.PocketRelay.Channels.Teams;

internal sealed partial class TeamsChannelConnector
{
    [LoggerMessage(EventId = 2102, Level = LogLevel.Warning, Message = "Entrega ao Workflow sem retorno utilizavel: {Status} (HTTP {HttpStatus}).")]
    private partial void LogDelivery(WebhookDeliveryStatus? status, int httpStatus);

    [LoggerMessage(
        EventId = 2104,
        Level = LogLevel.Warning,
        Message = "Conteudo do pedido excede Cards:MaxCardBytes ({MaxCardBytes}); habilite Cards:Continuation e o ramo relay.kind=info no Workflow.")]
    private partial void LogOversized(int maxCardBytes);

    [LoggerMessage(EventId = 2105, Level = LogLevel.Warning, Message = "Resposta do Workflow fora do contrato {{responder, data}}; ignorada.")]
    private partial void LogMalformedReply();

    [LoggerMessage(EventId = 2106, Level = LogLevel.Debug, Message = "Aviso nao enviado: Workflow:InfoBranch=false (ramo relay.kind=info ausente no Workflow).")]
    private partial void LogInfoBranchDisabled();
}
