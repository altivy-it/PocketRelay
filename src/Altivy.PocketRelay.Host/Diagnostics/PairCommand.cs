using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Identity;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Host.Diagnostics;

/// <summary>
/// Modo <c>--pair [canal]</c>: gera o código de pareamento (8 dígitos, uso único, prazo
/// <c>Identity:PairingCodeTimeToLive</c>) e o mostra somente neste terminal. Quem enviar
/// <c>/parear &lt;código&gt;</c> pelo canal passa a ser autorizado. O código fica no banco do Relay
/// (somente o hash), então o serviço em execução o reconhece sem reiniciar.
/// </summary>
internal static class PairCommand
{
    public const string Switch = "--pair";

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.Ordinal);

    /// <returns><c>0</c> com código gerado, <c>1</c> com pareamento desligado, <c>2</c> com canal desconhecido.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var index = Array.IndexOf(args, Switch);
        var requested = index + 1 < args.Length && !args[index + 1].StartsWith('-') ? args[index + 1] : null;
        var rest = args.Where((arg, position) => position != index && !(requested is not null && position == index + 1)).ToArray();
        using var host = PocketRelayServiceRegistration.CreateBuilder(rest).Build();
        var options = host.Services.GetRequiredService<IOptions<RelayOptions>>().Value;
        var channels = options.EffectiveChannels().Where(channel => channel.Enabled).Select(channel => channel.Name).ToList();
        var channel = requested ?? channels.FirstOrDefault();
        if (channel is null || !channels.Contains(channel, StringComparer.Ordinal))
        {
            await error.WriteLineAsync($"Canal desconhecido ou desligado: {requested}. Canais habilitados: {string.Join(", ", channels)}.");
            return 2;
        }

        try
        {
            var (code, expiresAt) = await host.Services.GetRequiredService<PairingService>().IssueAsync(channel, cancellationToken);
            await output.WriteLineAsync($"Código de pareamento do canal {channel}: {code}");
            await output.WriteLineAsync($"Válido até {expiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC, uma única vez.");
            await output.WriteLineAsync($"No canal, envie: /parear {code}");
            return 0;
        }
        catch (InvalidOperationException exception)
        {
            await error.WriteLineAsync(exception.Message);
            return 1;
        }
    }
}
