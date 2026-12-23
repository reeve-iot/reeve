using System.Text.RegularExpressions;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed partial class Transcript
{
    private readonly Lock gate = new();
    private readonly List<string> lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (gate)
            {
                return [.. lines];
            }
        }
    }

    public void Add(string line)
    {
        lock (gate)
        {
            lines.Add(Exponent().Replace(Moment().Replace(line, moment => IsNow(moment.Value) ? "<now>" : moment.Value), "$1E"));
        }
    }

    private static bool IsNow(string moment) =>
        DateTimeOffset.TryParse(moment, out var time) && (DateTimeOffset.UtcNow - time).Duration() < TimeSpan.FromHours(1);

    [GeneratedRegex(@"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)")]
    private static partial Regex Moment();

    [GeneratedRegex(@"(?<![\w-])(-?\d+(?:\.\d+)?)[eE]\+?(?=\d+(?![\w-]))")]
    private static partial Regex Exponent();
}
