# Avisos de terceiros

O Altivy Pocket Relay é distribuído sob a licença MIT ([LICENSE](LICENSE)). Os executáveis
Native AOT (`Altivy.PocketRelay.Host` e `pocket-relay-hook`) incluem os componentes abaixo,
compilados no próprio executável ou entregues ao lado dele (`libe_sqlite3.so`).

| Componente | Versão | Licença | Origem |
| --- | --- | --- | --- |
| .NET Runtime e bibliotecas base (Native AOT) | 10.0 | MIT | <https://github.com/dotnet/runtime> |
| Microsoft.Extensions.* (Hosting, Configuration, DependencyInjection, Logging, Options, Http, Diagnostics) | 10.0.15 | MIT | <https://github.com/dotnet/runtime> |
| Microsoft.Data.Sqlite | 10.0.15 | MIT | <https://github.com/dotnet/efcore> |
| SQLitePCLRaw (bundle_e_sqlite3, core, provider) | 2.1.13 | Apache-2.0 | <https://github.com/ericsink/SQLitePCL.raw> |
| SQLite (`libe_sqlite3.so`) | 3.x | Domínio público | <https://sqlite.org/copyright.html> |

Os textos completos das licenças MIT e Apache-2.0 estão nos repositórios de origem acima. O
Pocket Relay não modifica esses componentes. Ferramentas usadas só para compilar e testar
(SDK .NET, xUnit, Moq, Shouldly, coverlet) não fazem parte dos pacotes distribuídos.
