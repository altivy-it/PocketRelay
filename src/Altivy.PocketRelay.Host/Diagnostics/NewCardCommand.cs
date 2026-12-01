using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Channels.Teams;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Host.Diagnostics;

/// <summary>
/// Modo <c>--novo-cartao</c>: descarta o registro do cartão de composição aberto no banco do Relay.
/// O serviço em execução percebe na próxima consulta (<c>Workflow:PollInterval</c>) e publica um
/// cartão novo no chat do Workflow; sem o serviço, o próximo início publica o novo. Útil quando o
/// cartão sumiu do Teams (chat apagado ou limpo), caso em que não há onde digitar <c>/novo-cartao</c>.
/// </summary>
internal static class NewCardCommand
{
    public const string Switch = "--novo-cartao";

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.Ordinal);

    /// <returns><c>0</c> com o registro descartado (ou já ausente), <c>1</c> sem canal Teams habilitado.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        using var host = PocketRelayServiceRegistration.CreateBuilder([.. args.Where(arg => arg != Switch)]).Build();
        var options = host.Services.GetRequiredService<IOptions<RelayOptions>>().Value;
        if (options.TeamsChannel() is null)
        {
            await error.WriteLineAsync("Nenhum canal teams-workflow habilitado em Relay:Channels.");
            return 1;
        }

        var channel = TeamsChannelConnector.ResolveName(options);
        var state = host.Services.GetRequiredService<IChannelStateStore>();
        var existed = await state.GetStateAsync(channel, TeamsComposerService.StateKey, cancellationToken) is not null;
        await TeamsComposerService.DiscardAsync(state, channel, cancellationToken);
        await output.WriteLineAsync(existed
            ? $"Cartão de composição aberto do canal {channel} descartado. Em instantes um novo chega ao chat do Workflow (o anterior deixa de valer)."
            : $"Nenhum cartão de composição aberto registrado no canal {channel}; o Relay publica um novo ao iniciar ou ao concluir o ciclo atual.");
        if (!options.Workflow.Composer || options.DryRun)
            await output.WriteLineAsync("Atenção: Workflow:Composer=false ou DryRun=true; nenhum cartão é publicado nessa configuração.");

        return 0;
    }
}
