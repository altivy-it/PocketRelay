using System.Diagnostics;

namespace Altivy.PocketRelay.Host.Setup;

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed record ProcessResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Programas externos do assistente (<c>systemctl</c>, <c>loginctl</c>, <c>claude</c>...), sempre sem shell.</summary>
internal interface IProcessRunner
{
    /// <summary>Caminho absoluto do executável no PATH, ou <c>null</c>.</summary>
    string? Find(string name);

    /// <summary>Executa e captura a saída; com <paramref name="passthrough"/>, a saída vai direto para o terminal.</summary>
    Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken, bool passthrough = false, string? workingDirectory = null);
}

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class ProcessRunner : IProcessRunner
{
    public string? Find(string name)
    {
        if (name.Contains('/', StringComparison.Ordinal))
            return File.Exists(name) ? Path.GetFullPath(name) : null;

        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(folder, name);
            if (File.Exists(candidate) && (File.GetUnixFileMode(candidate) & UnixFileMode.UserExecute) != 0)
                return candidate;
        }

        return null;
    }

    public async Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken, bool passthrough = false, string? workingDirectory = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = !passthrough,
            RedirectStandardError = !passthrough,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Não foi possível iniciar {executable}.");
            var output = passthrough ? Task.FromResult(string.Empty) : process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = passthrough ? Task.FromResult(string.Empty) : process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return new ProcessResult(process.ExitCode, await output, await error);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            return new ProcessResult(127, string.Empty, exception.Message);
        }
    }
}
