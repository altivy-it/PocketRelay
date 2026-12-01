using System.Runtime.InteropServices;

namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// Arquivos e pastas privados do usuário: pastas <c>0700</c>, arquivos <c>0600</c> criados já com a
/// permissão final (nunca legíveis por outros, nem por um instante) e gravados por troca atômica.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static partial class PrivateFiles
{
    public const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode GroupOrOther =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>Cria a pasta (e as que faltam) com <c>0700</c>; uma pasta existente não é alterada.</summary>
    public static void EnsureDirectory(string path)
    {
        if (!Directory.Exists(path))
            _ = Directory.CreateDirectory(path, PrivateDirectory);
    }

    /// <summary>Grava o conteúdo com <c>0600</c> por arquivo temporário e troca atômica.</summary>
    public static void Write(string path, string content)
    {
        var folder = Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"Caminho sem pasta: {path}.");
        EnsureDirectory(folder);
        var temporary = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = PrivateFile,
            }))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(content);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    /// <summary>Copia um arquivo existente para outro caminho com <c>0600</c>.</summary>
    public static void Copy(string source, string destination) => Write(destination, File.ReadAllText(source));

    /// <summary>Indica que o arquivo ou pasta não é acessível por grupo nem por outros.</summary>
    public static bool IsPrivate(string path) => (File.GetUnixFileMode(path) & GroupOrOther) == 0;

    /// <summary>Copia para <c>&lt;arquivo&gt;.bak-&lt;data&gt;</c> (<c>0600</c>) antes de alterar; devolve o caminho da cópia.</summary>
    public static string Backup(string path, DateTimeOffset now)
    {
        var backup = $"{path}.bak-{now:yyyyMMdd-HHmmss}";
        Copy(path, backup);
        return backup;
    }

    /// <summary>Cria ou troca um link simbólico de forma atômica (link temporário e rename).</summary>
    public static void ReplaceSymbolicLink(string link, string target)
    {
        var folder = Path.GetDirectoryName(link) ?? throw new InvalidOperationException($"Caminho sem pasta: {link}.");
        _ = Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".{Path.GetFileName(link)}.{Guid.NewGuid():N}.tmp");
        _ = File.CreateSymbolicLink(temporary, target);

        // rename(2) troca o link de uma vez; File.Move recusa link que aponta para pasta.
        if (Rename(temporary, link) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            File.Delete(temporary);
            throw new IOException($"Não foi possível trocar o link {link} (errno {error}).");
        }
    }

    [LibraryImport("libc", EntryPoint = "rename", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Rename(string oldPath, string newPath);
}
