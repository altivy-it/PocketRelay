using System.Runtime.CompilerServices;

namespace Altivy.PocketRelay.Tests;

/// <summary>
/// Isola os testes dos dados reais do usuário: sem <c>Persistence:DatabaseFile</c>, o banco padrão
/// fica em <c>$XDG_DATA_HOME/pocketrelay</c>, aqui uma pasta temporária. Um host completo subido por um
/// teste nunca abre (nem migra) o banco do Relay instalado na máquina.
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void IsolateUserData()
    {
        var dataHome = Directory.CreateTempSubdirectory("pocketrelay-tests-data-").FullName;
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);
    }
}
