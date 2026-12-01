using Altivy.PocketRelay.Application.Identity;

namespace Altivy.PocketRelay.Host;

/// <summary>Carrega as identidades pareadas do banco antes de o Relay atender os canais.</summary>
internal sealed class IdentityLoader(IdentityRegistry registry) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => registry.LoadAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
