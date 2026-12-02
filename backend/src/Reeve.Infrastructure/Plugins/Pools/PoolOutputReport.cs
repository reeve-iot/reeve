using System.Globalization;
using Reeve.Application.Common;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools;

internal static class PoolOutputReport
{
    private const string Separator = " | ";

    internal static string Format(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
        {
            return "(no output)";
        }

        var limit = PoolCallLimits.MaxErrorMessageLength;
        var kept = new List<string>();
        var length = 0;
        var tooLong = 0;
        for (var index = lines.Count - 1; index >= 0; index--)
        {
            var line = LogValue.Safe(lines[index])!;
            if (line.Length > limit)
            {
                tooLong++;
                continue;
            }

            var added = line.Length + (kept.Count == 0 ? 0 : Separator.Length);
            if (length + added > limit)
            {
                break;
            }

            kept.Add(line);
            length += added;
        }

        kept.Reverse();
        var text = string.Join(Separator, kept);
        if (tooLong == 0)
        {
            return text;
        }

        var note = string.Create(CultureInfo.InvariantCulture, $"{tooLong} {(tooLong == 1 ? "line" : "lines")} too long to show");
        return kept.Count == 0 ? note : $"{text}{Separator}{note}";
    }
}
