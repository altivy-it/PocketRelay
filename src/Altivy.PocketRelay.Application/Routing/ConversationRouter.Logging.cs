using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Identity;

namespace Altivy.PocketRelay.Application.Routing;

internal sealed partial class ConversationRouter
{
    [LoggerMessage(EventId = 2201, Level = LogLevel.Warning, Message = "Entrada ignorada: remetente nao autorizado no canal {Channel} (identidade {Identity}).")]
    private partial void LogUnauthorized(string channel, string identity);

    [LoggerMessage(EventId = 2206, Level = LogLevel.Warning, Message = "Pareamento recusado no canal {Channel} (identidade {Identity}): {Result}.")]
    private partial void LogPairingRejected(string channel, string identity, PairingResult result);

    [LoggerMessage(EventId = 2207, Level = LogLevel.Information, Message = "Identidade {Identity} pareada no canal {Channel}.")]
    private partial void LogPaired(string channel, string identity);

    [LoggerMessage(EventId = 2208, Level = LogLevel.Information, Message = "Identidade {Identity} removida do canal {Channel}.")]
    private partial void LogForgotten(string channel, string identity);

    [LoggerMessage(EventId = 2202, Level = LogLevel.Error, Message = "Falha ao processar entrada do canal: {ExceptionType}.")]
    private partial void LogInputFailed(string exceptionType);

    [LoggerMessage(EventId = 2203, Level = LogLevel.Error, Message = "Falha ao processar evento do agente: {ExceptionType}.")]
    private partial void LogEventFailed(string exceptionType);

    [LoggerMessage(EventId = 2204, Level = LogLevel.Warning, Message = "Entrega ao canal {Channel} falhou: {Delivery}.")]
    private partial void LogDeliveryFailed(string channel, ChannelDelivery delivery);

    [LoggerMessage(EventId = 2205, Level = LogLevel.Error, Message = "Falha ao iniciar o agente {Agent}: {ExceptionType}.")]
    private partial void LogStartFailed(string agent, string exceptionType);

    [LoggerMessage(EventId = 2209, Level = LogLevel.Information, Message = "Sessão {SessionId} ({Agent}) excluída pelo canal.")]
    private partial void LogDeleted(string sessionId, string agent);
}
