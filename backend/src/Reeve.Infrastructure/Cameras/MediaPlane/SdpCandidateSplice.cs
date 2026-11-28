using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public static class SdpCandidateSplice
{
    public static string Merge(string answerSdp, IReadOnlyList<CameraSignal> candidates)
    {
        if (candidates.Count == 0 || string.IsNullOrEmpty(answerSdp))
        {
            return answerSdp;
        }

        var crlf = answerSdp.Contains("\r\n", StringComparison.Ordinal);
        var lines = answerSdp.Split('\n').Select(line => line.TrimEnd('\r')).ToList();

        var trailing = lines.Count > 0 && lines[^1].Length == 0;
        if (trailing)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var sections = lines.Select((line, index) => (line, index))
            .Where(l => l.line.StartsWith("m=", StringComparison.Ordinal))
            .Select(l => l.index)
            .ToList();
        if (sections.Count == 0)
        {
            return answerSdp;
        }

        foreach (var group in candidates
                     .Select(candidate => (Section: SectionOf(candidate, lines, sections), Line: LineOf(candidate)))
                     .Where(c => c.Line is not null)
                     .GroupBy(c => c.Section)
                     .OrderByDescending(g => g.Key))
        {
            var next = group.Key + 1 < sections.Count ? sections[group.Key + 1] : lines.Count;
            lines.InsertRange(next, group.Select(c => c.Line!));
        }

        var delimiter = crlf ? "\r\n" : "\n";
        return string.Join(delimiter, lines) + (trailing ? delimiter : string.Empty);
    }

    private static int SectionOf(CameraSignal candidate, List<string> lines, List<int> sections)
    {
        if (candidate.SdpMid is { Length: > 0 } mid)
        {
            var named = sections.FindIndex(start => MidOf(lines, sections, start) == mid);
            if (named >= 0)
            {
                return named;
            }
        }

        return candidate.SdpMLineIndex is { } index && index >= 0 && index < sections.Count ? index : 0;
    }

    private static string? MidOf(List<string> lines, List<int> sections, int start)
    {
        var position = sections.IndexOf(start);
        var end = position + 1 < sections.Count ? sections[position + 1] : lines.Count;
        for (var i = start; i < end; i++)
        {
            if (lines[i].StartsWith("a=mid:", StringComparison.Ordinal))
            {
                return lines[i]["a=mid:".Length..];
            }
        }

        return null;
    }

    private static string? LineOf(CameraSignal candidate)
    {
        var value = candidate.Candidate?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return value.StartsWith("a=", StringComparison.Ordinal) ? value : "a=" + value;
    }
}
