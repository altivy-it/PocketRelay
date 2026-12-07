using System.Runtime.CompilerServices;

namespace Altivy.PocketRelay.Tests;

/// <summary>
/// Isola os testes dos dados reais do usuário: sem <c>Persistence:DatabaseFile</c>, o banco padrão
/// fica em <c>$XDG_DATA_HOME/pocketrelay</c>, e sem <c>Health:File</c>, o estado de saúde fica em
/// <c>$XDG_STATE_HOME/pocketrelay</c>; aqui, as duas são pastas temporárias. Um host completo subido por
/// um teste nunca abre (nem migra) o banco do Relay instalado nem sobrescreve o <c>health.json</c> dele.
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void IsolateUserData()
    {
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Directory.CreateTempSubdirectory("pocketrelay-tests-data-").FullName);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Directory.CreateTempSubdirectory("pocketrelay-tests-state-").FullName);
    }
}
