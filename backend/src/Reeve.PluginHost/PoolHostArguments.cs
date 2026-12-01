using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Reeve.PluginHost;

public sealed partial record PoolHostArguments(string PoolId, Guid PoolReplicaId, string InHandle, string OutHandle)
{
    private const string PoolOption = "--pool";
    private const string ReplicaOption = "--replica";
    private const string InOption = "--in";
    private const string OutOption = "--out";

    private static readonly string[] Options = [PoolOption, ReplicaOption, InOption, OutOption];

    public static bool TryParse(IReadOnlyList<string> args, [NotNullWhen(true)] out PoolHostArguments? arguments, [NotNullWhen(false)] out string? error)
    {
        arguments = null;
        var values = new Dictionary<string, string>();
        var missingValue = new HashSet<string>();
        for (var index = 0; index < args.Count; index++)
        {
            var option = args[index];
            if (!Options.Contains(option))
            {
                error = $"Unknown option '{option}'.";
                return false;
            }

            if (values.ContainsKey(option) || missingValue.Contains(option))
            {
                error = $"The option {option} is given more than once.";
                return false;
            }

            if (index + 1 >= args.Count)
            {
                missingValue.Add(option);
                continue;
            }

            values[option] = args[++index];
        }

        foreach (var option in Options)
        {
            if (!values.ContainsKey(option))
            {
                error = $"The option {option} is required.";
                return false;
            }
        }

        if (!PoolIdPattern().IsMatch(values[PoolOption]))
        {
            error = $"The option {PoolOption} must match ^[a-z0-9-]{{1,63}}$.";
            return false;
        }

        if (!Guid.TryParse(values[ReplicaOption], out var replicaId))
        {
            error = $"The option {ReplicaOption} must be a GUID.";
            return false;
        }

        if (values[InOption].Length == 0)
        {
            error = $"The option {InOption} must not be empty.";
            return false;
        }

        if (values[OutOption].Length == 0)
        {
            error = $"The option {OutOption} must not be empty.";
            return false;
        }

        arguments = new PoolHostArguments(values[PoolOption], replicaId, values[InOption], values[OutOption]);
        error = null;
        return true;
    }

    [GeneratedRegex(@"^[a-z0-9-]{1,63}\z")]
    private static partial Regex PoolIdPattern();
}
