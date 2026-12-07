using Altivy.PocketRelay.Application.Configuration;

namespace Altivy.PocketRelay.Host.Health;

/// <summary>
/// Rotação do <c>relay.log</c> do serviço nativo (S7-02), no modo <c>copytruncate</c>: o systemd abre o
/// arquivo com <c>O_APPEND</c> e segue escrevendo nele, então o Relay copia o conteúdo para
/// <c>relay.log.1</c> (deslocando as cópias antigas) e zera o original. Também mantém o arquivo e as
/// cópias com <c>0600</c>, mesmo quando o systemd o criou com o <c>UMask</c> do serviço.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class LogFileRotator
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// Arquivo de log: o configurado ou, sem configuração, o destino da saída padrão quando ela é um
    /// arquivo comum (<c>StandardOutput=append:</c>); terminal, pipe, socket ou journal ficam de fora.
    /// </summary>
    public static string? Resolve(LogOptions options, string standardOutput = "/proc/self/fd/1")
    {
        if (!options.Rotate)
            return null;

        if (!string.IsNullOrWhiteSpace(options.File))
            return options.File;

        try
        {
            var target = File.ResolveLinkTarget(standardOutput, returnFinalTarget: false)?.FullName;
            return target is not null && Path.IsPathRooted(target) && !target.StartsWith("/dev/", StringComparison.Ordinal) && File.Exists(target)
                ? target
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Confere permissão e tamanho de <paramref name="path"/>; devolve <see langword="true"/> quando rodou o arquivo.</summary>
    public static bool Check(string? path, LogOptions options)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        Protect(path);
        if (new FileInfo(path).Length < options.MaxBytes)
            return false;

        File.Delete(Copy(path, options.Keep));
        for (var index = options.Keep - 1; index >= 1; index--)
        {
            if (File.Exists(Copy(path, index)))
                File.Move(Copy(path, index), Copy(path, index + 1), overwrite: true);
        }

        File.Copy(path, Copy(path, 1), overwrite: true);
        Protect(Copy(path, 1));
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            stream.SetLength(0);

        return true;
    }

    internal static string Copy(string path, int index) => $"{path}.{index}";

    private static void Protect(string path)
    {
        if (File.GetUnixFileMode(path) != Private)
            File.SetUnixFileMode(path, Private);
    }
}
