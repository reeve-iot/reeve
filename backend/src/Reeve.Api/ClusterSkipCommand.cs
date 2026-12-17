using System.Globalization;
using System.Text.Json;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api;

internal static class ClusterSkipCommand
{
    public const string Flag = "--cluster-skip";

    private const string Usage = "Usage: --cluster-skip open --type <type> --from <seq> --reason <text> --by <name> | " +
                                 "--cluster-skip close --id <id> --by <name> | --cluster-skip list";

    private const string SkipsSection = "skips";
    private const string OpenKey = "open";

    private static readonly string[] OpenFlags = ["type", "from", "reason", "by"];
    private static readonly string[] CloseFlags = ["id", "by"];

    public static bool IsRequested(string[] args) => args.Contains(Flag, StringComparer.Ordinal);

    public static async Task<int> RunAsync(
        string[] args,
        Func<IChangeSkip> changeSkip,
        Func<IClusterStatus> clusterStatus,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (!TryParse(args, out var command))
        {
            await error.WriteLineAsync(Usage);
            return 1;
        }

        if (command.List)
        {
            return await ListAsync(clusterStatus, output, error, cancellationToken);
        }

        try
        {
            var skips = changeSkip();
            if (command.Request is { } request)
            {
                var opened = await skips.OpenAsync(request, cancellationToken);
                if (opened is SkipOpenResult.Opened success)
                {
                    await output.WriteLineAsync($"Opened {success.SkipId}");
                    return 0;
                }

                await output.WriteLineAsync($"Refused(AckedSeq {((SkipOpenResult.Refused)opened).AckedSeq})");
                return 2;
            }

            var repairSeq = await skips.CloseAsync(command.SkipId, command.By, cancellationToken);
            await output.WriteLineAsync($"Closed {command.SkipId}, repair seq {repairSeq}");
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Cluster skip command timed out while waiting for the standby; check cluster state before retrying.");
            return 1;
        }
        catch (Exception ex)
        {
            await error.WriteLineAsync($"Cluster skip command failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> ListAsync(
        Func<IClusterStatus> clusterStatus, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        try
        {
            var read = await clusterStatus().ReadAsync(cancellationToken);
            var sections = read.Members
                .Where(member => ReplicaRunning.IsRunning(member))
                .SelectMany(member => member.Sections.Where(section => section.Name == SkipsSection))
                .ToList();
            if (sections.Count == 0)
            {
                await error.WriteLineAsync("No member reports a skips section; wait for a replica to join and retry.");
                return 1;
            }

            if (sections.FirstOrDefault(section => section.Values.ValueKind != JsonValueKind.Object ||
                                                   !section.Values.TryGetProperty(OpenKey, out _)) is not null)
            {
                await error.WriteLineAsync(ShapeProblem($"'{OpenKey}' is missing"));
                return 1;
            }

            var reports = sections
                .Where(section => section.Values.GetProperty(OpenKey).ValueKind != JsonValueKind.Null)
                .OrderByDescending(section => ReadAt(section) ?? DateTimeOffset.MinValue)
                .ThenBy(section => section.Age)
                .ToList();
            if (reports.Count == 0)
            {
                await error.WriteLineAsync("No member has read the skips yet; wait for a replica to read the open skips and retry.");
                return 1;
            }

            var lines = new List<string>();
            if (!TryFormat(reports[0].Values.GetProperty(OpenKey), lines, out var problem))
            {
                await error.WriteLineAsync(ShapeProblem(problem));
                return 1;
            }

            var readAt = ReadAt(reports[0]);
            var asOf = readAt is { } at ? $"read {at:u}" : $"reported {reports[0].Age.TotalSeconds:0}s ago";
            await output.WriteLineAsync(lines.Count == 0 ? $"No open skips ({asOf})." : $"Open skips ({asOf}):");
            foreach (var line in lines)
            {
                await output.WriteLineAsync(line);
            }

            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Cluster skip list timed out reading the cluster status.");
            return 1;
        }
        catch (Exception ex)
        {
            await error.WriteLineAsync($"Cluster skip list failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static string ShapeProblem(string problem) =>
        $"The skips section is not in the expected shape ({problem}); the cluster library may have changed it.";

    private static DateTimeOffset? ReadAt(ClusterStatusSection section) =>
        section.Values.TryGetProperty("readAt", out var element) && element.ValueKind == JsonValueKind.String &&
        element.TryGetDateTimeOffset(out var at) ? at : null;

    private static string Clean(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));

    private static bool TryFormat(JsonElement open, List<string> lines, out string problem)
    {
        problem = string.Empty;
        if (open.ValueKind != JsonValueKind.Array)
        {
            problem = $"'{OpenKey}' is not an array";
            return false;
        }

        foreach (var skip in open.EnumerateArray())
        {
            if (!TryNumber(skip, "id", out var id, out problem) || !TryNumber(skip, "fromSeq", out var fromSeq, out problem) ||
                !TryText(skip, "aggregateType", out var type, out problem) || !TryText(skip, "reason", out var reason, out problem) ||
                !TryText(skip, "openedBy", out var by, out problem) || !TryText(skip, "openedAt", out var at, out problem))
            {
                return false;
            }

            lines.Add($"Skip {id}: type {Clean(type)}, from seq {fromSeq}, opened by {Clean(by)} at {Clean(at)}: {Clean(reason)}");
        }

        return true;
    }

    private static bool TryNumber(JsonElement skip, string key, out long value, out string problem)
    {
        value = 0;
        problem = $"'{key}' is missing or not a number";
        return skip.ValueKind == JsonValueKind.Object && skip.TryGetProperty(key, out var element) && element.TryGetInt64(out value);
    }

    private static bool TryText(JsonElement skip, string key, out string value, out string problem)
    {
        value = string.Empty;
        problem = $"'{key}' is missing or not text";
        if (skip.ValueKind != JsonValueKind.Object || !skip.TryGetProperty(key, out var element) ||
            element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString()!;
        return true;
    }

    private static bool TryParse(string[] args, out ParsedCommand command)
    {
        command = default;
        var flagIndex = Array.IndexOf(args, Flag);
        if (flagIndex < 0 || flagIndex + 1 >= args.Length)
        {
            return false;
        }

        var subcommand = args[flagIndex + 1];
        var expected = subcommand switch
        {
            "open" => OpenFlags,
            "close" => CloseFlags,
            "list" => [],
            _ => null
        };
        var rest = args[(flagIndex + 2)..];
        if (expected is null || rest.Length != expected.Length * 2)
        {
            return false;
        }

        if (subcommand == "list")
        {
            command = new ParsedCommand(null, 0, string.Empty, List: true);
            return true;
        }

        if (!TryReadValues(rest, expected, out var values))
        {
            return false;
        }

        return subcommand == "open"
            ? TryBuildOpenCommand(values, out command)
            : TryBuildCloseCommand(values, out command);
    }

    private static bool TryReadValues(string[] rest, string[] expected, out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < rest.Length; i += 2)
        {
            var name = rest[i].StartsWith("--", StringComparison.Ordinal) ? rest[i][2..] : string.Empty;
            if (!expected.Contains(name, StringComparer.Ordinal) || string.IsNullOrWhiteSpace(rest[i + 1]) ||
                !values.TryAdd(name, rest[i + 1]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryBuildOpenCommand(Dictionary<string, string> values, out ParsedCommand command)
    {
        command = default;
        if (!TryPositive(values["from"], out var from))
        {
            return false;
        }

        command = new ParsedCommand(new SkipRequest(values["type"], from, values["reason"], values["by"]), 0, values["by"]);
        return true;
    }

    private static bool TryBuildCloseCommand(Dictionary<string, string> values, out ParsedCommand command)
    {
        command = default;
        if (!TryPositive(values["id"], out var id))
        {
            return false;
        }

        command = new ParsedCommand(null, id, values["by"]);
        return true;
    }

    private static bool TryPositive(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 1;

    private readonly record struct ParsedCommand(SkipRequest? Request, long SkipId, string By, bool List = false);
}
