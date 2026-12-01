namespace Reeve.Infrastructure.Plugins.Pools;

internal static class PoolChildEnvironment
{
    private const string RuntimePrefix = "DOTNET_";

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "HOME",
        "USER",
        "TMPDIR",
        "TMP",
        "TEMP",
        "LANG",
        "LC_ALL",
        "TZ",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
        "XDG_CACHE_HOME",
        "SystemRoot",
    };

    internal static IReadOnlyDictionary<string, string> Select(IEnumerable<KeyValuePair<string, string>> environment) =>
        environment
            .Where(variable => Names.Contains(variable.Key) || variable.Key.StartsWith(RuntimePrefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(variable => variable.Key, variable => variable.Value, StringComparer.Ordinal);
}
