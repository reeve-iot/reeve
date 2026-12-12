using System.Globalization;
using Reeve.Cluster;

namespace Reeve.Api;

internal static class ClusterFloorCommand
{
    public const string Flag = "--cluster-floor";

    private const string Usage = "Usage: --cluster-floor lower-version --version <X.Y.Z|none> --by <name> | " +
                                 "--cluster-floor lower-protocol --protocol <N> --by <name>";

    public static bool IsRequested(string[] args) => args.Contains(Flag, StringComparer.Ordinal);

    public static async Task<int> RunAsync(
        string[] args,
        Func<IClusterFloorCommand> floors,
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

        try
        {
            var running = (await clusterStatus().ReadAsync(cancellationToken)).Members
                .Where(member => member.LeaseValid && member.State != "joining")
                .Select(member => $"{member.ReplicaId} ({member.State})")
                .ToList();
            if (running.Count > 0)
            {
                await error.WriteLineAsync(
                    $"Refused: {string.Join(", ", running)} hold a valid lease; stop them; a stopped or crashed one still blocks until its lease ends (LeaseTtl, 30 s by default), so wait, then run the command again.");
                return 3;
            }

            var result = command.LowerVersion
                ? await floors().LowerVersionFloorAsync(command.Version, command.By, cancellationToken)
                : await floors().LowerProtocolFloorAsync(command.Protocol, command.By, cancellationToken);
            switch (result)
            {
                case FloorLowering.Lowered:
                    await output.WriteLineAsync(command.LowerVersion
                        ? $"Lowered version floor to {command.Version ?? "none"} (by {command.By})"
                        : $"Lowered protocol floor to {command.Protocol} (by {command.By})");
                    return 0;
                case FloorLowering.NotAbove:
                    await output.WriteLineAsync(command.LowerVersion
                        ? $"Not lowered: the version floor is already at or below {command.Version ?? "none"}"
                        : $"Not lowered: the protocol floor is already at or below {command.Protocol}");
                    return 0;
                case FloorLowering.Changed:
                    await output.WriteLineAsync("Changed: the floor moved while the command ran; run it again");
                    return 2;
                default:
                    await error.WriteLineAsync($"Cluster floor command failed: unknown outcome {(int)result}.");
                    return 1;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Cluster floor command timed out waiting for the standby; the floor may have been lowered; run the command again: a lowering that landed answers \"Not lowered\".");
            return 1;
        }
        catch (Exception ex)
        {
            await error.WriteLineAsync($"Cluster floor command failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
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
            "lower-version" => new[] { "version", "by" },
            "lower-protocol" => new[] { "protocol", "by" },
            _ => null
        };
        var rest = args[(flagIndex + 2)..];
        if (expected is null || rest.Length != expected.Length * 2)
        {
            return false;
        }

        if (!TryReadValues(rest, expected, out var values))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(values.GetValueOrDefault("by")))
        {
            return false;
        }

        return subcommand == "lower-version"
            ? TryBuildVersionCommand(values, out command)
            : TryBuildProtocolCommand(values, out command);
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

    private static bool TryBuildVersionCommand(Dictionary<string, string> values, out ParsedCommand command)
    {
        command = default;
        var version = values["version"] == "none" ? null : values["version"];
        if (version is not null && !IsNumericVersion(version))
        {
            return false;
        }

        command = new ParsedCommand(true, version, 0, values["by"]);
        return true;
    }

    private static bool TryBuildProtocolCommand(Dictionary<string, string> values, out ParsedCommand command)
    {
        command = default;
        if (!int.TryParse(values["protocol"], NumberStyles.None, CultureInfo.InvariantCulture, out var protocol) || protocol <= 0)
        {
            return false;
        }

        command = new ParsedCommand(false, null, protocol, values["by"]);
        return true;
    }

    private static bool IsNumericVersion(string version)
    {
        var parts = version.Split('.');
        return parts.Length == 3 && parts.All(part =>
            part.Length > 0 && part.All(char.IsAsciiDigit) &&
            uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _));
    }

    private readonly record struct ParsedCommand(bool LowerVersion, string? Version, int Protocol, string By);
}
