using System.Reflection;
using System.Runtime.InteropServices;

namespace Altivy.PocketRelay.Host.Setup;

/// <summary>Versão do pacote em execução, RID e ordem SemVer das pastas de versão.</summary>
internal static class ProductVersion
{
    /// <summary>Versão SemVer do produto, sem os metadados de build (<c>+sha</c>).</summary>
    public static string Current { get; } = Strip(
        typeof(ProductVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0");

    /// <summary>RID do pacote para a arquitetura da máquina (<c>linux-x64</c> ou <c>linux-arm64</c>).</summary>
    public static string Rid => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "linux-x64",
        Architecture.Arm64 => "linux-arm64",
        var other => throw new PlatformNotSupportedException($"Arquitetura sem pacote do Pocket Relay: {other}."),
    };

    /// <summary>Ordem SemVer: núcleo numérico e, com o mesmo núcleo, a estável depois da prerelease.</summary>
    public static IComparer<string> Comparer { get; } = Comparer<string>.Create(Compare);

    public static string Strip(string version)
    {
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        var value = plus >= 0 ? version[..plus] : version;
        return value.StartsWith('v') ? value[1..] : value;
    }

    public static bool IsValid(string version) => TryParse(version, out _, out _);

    public static int Compare(string? left, string? right)
    {
        var leftValid = TryParse(left, out var leftCore, out var leftPre);
        var rightValid = TryParse(right, out var rightCore, out var rightPre);
        if (!leftValid || !rightValid)
            return leftValid != rightValid ? leftValid.CompareTo(rightValid) : string.CompareOrdinal(left, right);

        var core = leftCore.CompareTo(rightCore);
        if (core != 0)
            return core;

        if (leftPre.Length == 0 || rightPre.Length == 0)
            return (leftPre.Length == 0).CompareTo(rightPre.Length == 0);

        return ComparePrerelease(leftPre, rightPre);
    }

    private static bool TryParse(string? text, out Version core, out string prerelease)
    {
        core = new Version(0, 0, 0);
        prerelease = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var value = Strip(text);
        var dash = value.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            prerelease = value[(dash + 1)..];
            value = value[..dash];
            if (prerelease.Length == 0)
                return false;
        }

        return value.Count(character => character == '.') == 2 && Version.TryParse(value, out core!);
    }

    private static int ComparePrerelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        for (var index = 0; index < Math.Min(leftParts.Length, rightParts.Length); index++)
        {
            var leftNumber = int.TryParse(leftParts[index], out var leftValue);
            var rightNumber = int.TryParse(rightParts[index], out var rightValue);
            var result = leftNumber && rightNumber
                ? leftValue.CompareTo(rightValue)
                : leftNumber != rightNumber ? (leftNumber ? -1 : 1) : string.CompareOrdinal(leftParts[index], rightParts[index]);
            if (result != 0)
                return result;
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }
}
