using System.Reflection;
using System.Text.RegularExpressions;

namespace Deviant.Desktop;

/// <summary>Display the source revision carried by the executable, not the module GUID.</summary>
internal static class BuildIdentity
{
    private static readonly Regex InformationalVersion = new(
        @"\A(?<version>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-(?:[0-9A-Za-z-]+)(?:\.[0-9A-Za-z-]+)*)?)(?:\+(?<metadata>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Display(Assembly assembly) => Format(assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string Format(string? informationalVersion)
    {
        if (string.IsNullOrEmpty(informationalVersion) || informationalVersion.Length > 256)
            return "Build unknown";
        var match = InformationalVersion.Match(informationalVersion);
        if (!match.Success) return "Build unknown";
        string version = match.Groups["version"].Value;
        // A numeric prerelease identifier with leading zeroes is not valid SemVer.
        int prerelease = version.IndexOf('-');
        if (prerelease >= 0 && version[(prerelease + 1)..].Split('.').Any(part =>
            part.Length > 1 && part[0] == '0' && part.All(char.IsAsciiDigit)))
            return "Build unknown";
        string metadata = match.Groups["metadata"].Value;
        if (metadata.Length is 40 or 64 && metadata.All(char.IsAsciiHexDigit))
            return "Build " + metadata[..7].ToLowerInvariant();
        return "Build " + version + " (commit unavailable)";
    }
}
