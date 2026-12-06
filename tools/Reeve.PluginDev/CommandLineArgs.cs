namespace Reeve.PluginDev;

internal static class CommandLineArgs
{
    public static IReadOnlyDictionary<string, string> Parse(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) continue;
            var key = a[2..];
            if (key.Contains('='))
            {
                var idx = key.IndexOf('=');
                result[key[..idx]] = key[(idx + 1)..];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                result[key] = args[i + 1];
                i++;
            }
            else
            {
                result[key] = "true";
            }
        }
        return result;
    }

    public static bool IsHelp(string[] args) => args is ["--help"] or ["-h"] or ["help"];

    public static string Require(this IReadOnlyDictionary<string, string> args, string key)
    {
        if (!args.TryGetValue(key, out var value) || string.IsNullOrEmpty(value))
        {
            throw new MissingArgumentException(key);
        }
        return value;
    }
}

internal sealed class MissingArgumentException(string argument) : ArgumentException($"Missing required --{argument} argument.");
