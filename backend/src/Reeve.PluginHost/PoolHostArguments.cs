using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Reeve.PluginHost;

public sealed partial record PoolHostArguments(string PoolId, Guid PoolReplicaId, string InHandle, string OutHandle)
{
    internal const string PoolIdShape = @"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z";

    private const string PoolOption = "--pool";
    private const string ReplicaOption = "--replica";
    private const string InOption = "--in";
    private const string OutOption = "--out";

    private static readonly string[] Options = [PoolOption, ReplicaOption, InOption, OutOption];

    public static bool TryParse(IReadOnlyList<string> args, [NotNullWhen(true)] out PoolHostArguments? arguments, [NotNullWhen(false)] out string? error)
    {
        arguments = null;
        if (args.Count == 0)
        {
            error = $"Without arguments, {PoolConnectSettings.PoolIdVariable}, {PoolConnectSettings.UrlVariable}, {PoolConnectSettings.FilesDirectoryVariable} and a token ({PoolConnectSettings.TokenVariable} or {PoolConnectSettings.TokenFileVariable}) select the mode that connects to a backend. Set them to run this process as a pool that connects. The backend starts the other mode with the options {PoolOption}, {ReplicaOption}, {InOption} and {OutOption}.";
            return false;
        }

        ScanOptions(args, out var values, out var unknown, out var duplicate);

        if (unknown is not null)
        {
            error = $"Unknown option '{unknown}'.";
            return false;
        }

        if (duplicate is not null)
        {
            error = $"The option {duplicate} is given more than once.";
            return false;
        }

        if (!AllOptionsPresent(values, out error))
        {
            return false;
        }

        if (!IsPoolId(values[PoolOption]))
        {
            error = $"The option {PoolOption} must match {PoolIdShape}.";
            return false;
        }

        if (!Guid.TryParse(values[ReplicaOption], out var replicaId))
        {
            error = $"The option {ReplicaOption} must be a GUID.";
            return false;
        }

        if (!IsHandle(values[InOption]))
        {
            error = $"The option {InOption} must be a non-negative integer.";
            return false;
        }

        if (!IsHandle(values[OutOption]))
        {
            error = $"The option {OutOption} must be a non-negative integer.";
            return false;
        }

        arguments = new PoolHostArguments(values[PoolOption], replicaId, values[InOption], values[OutOption]);
        error = null;
        return true;
    }

    private static void ScanOptions(IReadOnlyList<string> args, out Dictionary<string, string> values, out string? unknown, out string? duplicate)
    {
        values = new Dictionary<string, string>();
        var seen = new HashSet<string>();
        unknown = null;
        duplicate = null;
        var index = 0;
        while (index < args.Count)
        {
            var option = args[index++];
            if (!Options.Contains(option))
            {
                unknown ??= option;
                continue;
            }

            if (seen.Contains(option))
            {
                duplicate ??= option;
            }

            seen.Add(option);
            if (index < args.Count)
            {
                values.TryAdd(option, args[index++]);
            }
        }
    }

    private static bool AllOptionsPresent(Dictionary<string, string> values, [NotNullWhen(false)] out string? error)
    {
        foreach (var option in Options)
        {
            if (!values.ContainsKey(option))
            {
                error = $"The option {option} is required.";
                return false;
            }
        }

        error = null;
        return true;
    }

    internal static bool IsPoolId(string value) => PoolIdPattern().IsMatch(value);

    private static bool IsHandle(string value) =>
        value.Length > 0 && value.All(char.IsAsciiDigit) && int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);

    [GeneratedRegex(PoolIdShape)]
    private static partial Regex PoolIdPattern();
}
