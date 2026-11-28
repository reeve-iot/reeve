namespace Reeve.Infrastructure.Cameras.MediaPlane;

public static class SdpOfferNarrowing
{
    private static readonly string[] Unreadable = ["multiopus"];

    public static string ForCamera(string offerSdp)
    {
        if (string.IsNullOrEmpty(offerSdp))
        {
            return offerSdp;
        }

        var crlf = offerSdp.Contains("\r\n", StringComparison.Ordinal);
        var lines = offerSdp.Split('\n').Select(line => line.TrimEnd('\r')).ToList();

        var trailing = lines.Count > 0 && lines[^1].Length == 0;
        if (trailing)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var starts = lines.Select((line, index) => (line, index))
            .Where(l => l.line.StartsWith("m=", StringComparison.Ordinal))
            .Select(l => l.index)
            .ToList();

        var narrowed = false;
        for (var section = starts.Count - 1; section >= 0; section--)
        {
            var from = starts[section];
            var to = section + 1 < starts.Count ? starts[section + 1] : lines.Count;
            narrowed |= NarrowSection(lines, from, to);
        }

        if (!narrowed)
        {
            return offerSdp;
        }

        var delimiter = crlf ? "\r\n" : "\n";
        return string.Join(delimiter, lines) + (trailing ? delimiter : string.Empty);
    }

    private static bool NarrowSection(List<string> lines, int from, int to)
    {
        var fields = lines[from].Split(' ');
        if (fields.Length <= 3)
        {
            return false;
        }

        var dropped = fields[3..]
            .Where(payload => Unreadable.Any(codec => Names(lines, from, to, payload, codec)))
            .ToHashSet(StringComparer.Ordinal);
        if (dropped.Count == 0)
        {
            return false;
        }

        foreach (var payload in fields[3..].Where(p => !dropped.Contains(p)).ToList())
        {
            if (dropped.Any(gone => Has(lines, from, to, $"a=fmtp:{payload} apt={gone}")))
            {
                dropped.Add(payload);
            }
        }

        var kept = fields[3..].Where(payload => !dropped.Contains(payload)).ToArray();
        if (kept.Length == 0)
        {
            return false;
        }

        lines[from] = string.Join(' ', fields[..3].Concat(kept));
        for (var index = to - 1; index > from; index--)
        {
            if (dropped.Any(payload => Describes(lines[index], payload)))
            {
                lines.RemoveAt(index);
            }
        }

        return true;
    }

    private static bool Names(List<string> lines, int from, int to, string payload, string codec) =>
        Enumerable.Range(from + 1, to - from - 1).Any(index =>
            lines[index].StartsWith($"a=rtpmap:{payload} {codec}/", StringComparison.OrdinalIgnoreCase));

    private static bool Has(List<string> lines, int from, int to, string line) =>
        Enumerable.Range(from + 1, to - from - 1)
            .Any(index => lines[index].Equals(line, StringComparison.Ordinal));

    private static bool Describes(string line, string payload) =>
        line.StartsWith($"a=rtpmap:{payload} ", StringComparison.Ordinal)
        || line.StartsWith($"a=fmtp:{payload} ", StringComparison.Ordinal)
        || line.StartsWith($"a=rtcp-fb:{payload} ", StringComparison.Ordinal);
}
