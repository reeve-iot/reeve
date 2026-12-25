using System.Text.RegularExpressions;

namespace Reeve.PluginHost.Python;

internal sealed partial record PythonNeed(Version Version, bool OrLater)
{
    public static PythonNeed? Parse(string? text) =>
        text is not null && Format().Match(text) is { Success: true } match && Version.TryParse(match.Groups["version"].ValueSpan, out var version)
            ? new PythonNeed(version, match.Groups["later"].Success)
            : null;

    public bool Accepts(Version offered) =>
        OrLater ? offered >= Version : offered.Major == Version.Major && offered.Minor == Version.Minor;

    public override string ToString() => OrLater ? $"Python {Version} or later" : $"Python {Version}";

    [GeneratedRegex(@"\A(?<later>>=)?(?<version>[0-9]+\.[0-9]+)\z", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Format();
}
