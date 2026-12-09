using System.Globalization;
using System.Reflection;
using System.Text;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol;

public static class PoolBuild
{
    public const int MaxPrintableLength = 128;

    public static string Current { get; } = Compose(
        typeof(PoolBuild).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
        PoolBuildSource.Identity);

    public static string Compose(string informationalVersion, string sourceIdentity) =>
        informationalVersion.Contains('+', StringComparison.Ordinal)
            ? $"{informationalVersion}.{sourceIdentity}"
            : $"{informationalVersion}+{sourceIdentity}";

    public static string Printable(string build)
    {
        var kept = new StringBuilder(build.Length);
        foreach (var rune in build.EnumerateRunes())
        {
            if (!IsHidden(rune))
            {
                kept.Append(rune.ToString());
            }
        }

        return PoolCallLimits.CutTo(kept.ToString(), MaxPrintableLength);
    }

    private static bool IsHidden(Rune rune) =>
        Rune.IsControl(rune)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format;
}
