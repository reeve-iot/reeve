using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Reeve.PluginHost.Protocol.Python;

namespace Reeve.PluginHost.Python;

internal sealed partial record PythonBuild(Version Version, string Release)
{
    public string Name => $"{Version}-{Release}";

    public (Version Version, string Release) Age => (Version, Release);

    public static PythonBuild? Parse(string name) => Named().Match(name) is { Success: true } match ? Of(match) : null;

    [GeneratedRegex(@"\A(?<version>[0-9]+\.[0-9]+\.[0-9]+)-(?<release>[0-9]+)\z", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Named();

    internal static PythonBuild Of(Match match) => new(Version.Parse(match.Groups["version"].ValueSpan), match.Groups["release"].Value);
}

internal sealed partial record PythonArchive(PythonBuild Build, string File, string Sha256)
{
    public static string Machine => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";

    public static PythonArchive? Newest(string list, PythonChoice choice) =>
        Listed().Matches(list)
            .Where(static match => match.Groups["machine"].Value == Machine)
            .Select(static match => new PythonArchive(PythonBuild.Of(match), match.Groups["file"].Value, match.Groups["sha256"].Value))
            .Where(archive => choice.Accepts(archive.Build.Version))
            .MaxBy(static archive => archive.Build.Age);

    [GeneratedRegex(@"^(?<sha256>[0-9a-f]{64})  (?<file>cpython-(?<version>[0-9]+\.[0-9]+\.[0-9]+)\+(?<release>[0-9]+)-(?<machine>[a-z0-9_]+)-unknown-linux-gnu-install_only_stripped\.tar\.gz)\r?$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.Multiline)]
    private static partial Regex Listed();
}
