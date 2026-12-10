using System.Globalization;
using System.Text;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol;

public static class PoolPrintable
{
    public static string Cut(string text, int maxLength)
    {
        var kept = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (!IsHidden(rune))
            {
                kept.Append(rune.ToString());
            }
        }

        return PoolCallLimits.CutTo(kept.ToString(), maxLength);
    }

    private static bool IsHidden(Rune rune) =>
        Rune.IsControl(rune)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format;
}
