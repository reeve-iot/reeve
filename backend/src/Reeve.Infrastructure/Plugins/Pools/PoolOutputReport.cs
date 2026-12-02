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
        var tooLong = lines.Count(line => LogValue.Safe(line)!.Length > limit);
        var note = tooLong == 0 ? null : TooLongNote(tooLong);
        var budget = note is null ? limit : limit - Separator.Length - note.Length;
        var kept = new List<string>();
        var length = 0;
        for (var index = lines.Count - 1; index >= 0; index--)
        {
            var line = LogValue.Safe(lines[index])!;
            if (line.Length > limit)
            {
                continue;
            }

            var added = line.Length + (kept.Count == 0 ? 0 : Separator.Length);
            if (length + added > budget)
            {
                break;
            }

            kept.Add(line);
            length += added;
        }

        kept.Reverse();
        var text = string.Join(Separator, kept);
        if (note is null)
        {
            return text;
        }

        return kept.Count == 0 ? note : $"{text}{Separator}{note}";
    }

    private static string TooLongNote(int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "line" : "lines")} too long to show");
}
