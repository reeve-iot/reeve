using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Python;

namespace Reeve.PluginHost;

internal sealed partial class PoolConnectSettings
{
    public const string PoolIdVariable = "REEVE_POOL_ID";
    public const string UrlVariable = "REEVE_POOL_URL";
    public const string TokenVariable = "REEVE_POOL_TOKEN";
    public const string TokenFileVariable = "REEVE_POOL_TOKEN_FILE";
    public const string FilesDirectoryVariable = "REEVE_POOL_FILES_DIR";

    internal const string PoolIdShape = @"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z";

    internal static readonly string RefusedStartText =
        $"Reeve.PluginHost takes no arguments and runs only as a pool that joins the cluster of a backend: set {PoolIdVariable}, {UrlVariable}, {FilesDirectoryVariable}, {PoolSiloEndpointSettings.SiloPortVariable}, {PoolSiloEndpointSettings.GatewayPortVariable}, {PoolHealthSettings.PortVariable} and a token ({TokenVariable} or {TokenFileVariable}) to start it.";

    private const char FirstVisibleAscii = '!';
    private const char LastVisibleAscii = '~';

    private PoolConnectSettings(string poolId, Uri url, string token, PoolFileDirectory filesDirectory, PoolSiloEndpointSettings silo, PoolHealthSettings health, NativePluginSettings native, PythonSettings python)
    {
        Silo = silo;
        Health = health;
        Native = native;
        Python = python;
        PoolId = poolId;
        Url = url;
        Token = token;
        FilesDirectory = filesDirectory;
    }

    public string PoolId { get; }

    public Uri Url { get; }

    public string Token { get; }

    public PoolFileDirectory FilesDirectory { get; }

    public PoolSiloEndpointSettings Silo { get; }

    public PoolHealthSettings Health { get; }

    public NativePluginSettings Native { get; }

    public PythonSettings Python { get; }

    public static bool TryRead(Func<string, string?> lookup, Func<string, string?> readFile, [NotNullWhen(true)] out PoolConnectSettings? settings, [NotNullWhen(false)] out string? error)
    {
        settings = null;
        var poolId = lookup(PoolIdVariable);
        if (poolId is null || !IsPoolId(poolId))
        {
            error = $"{PoolIdVariable} must match {PoolIdShape}.";
            return false;
        }

        if (!TryReadUrl(lookup(UrlVariable), out var url))
        {
            error = $"{UrlVariable} must be an absolute URL with the scheme ws, wss, http or https.";
            return false;
        }

        if (!TryReadToken(lookup, readFile, out var token, out error))
        {
            return false;
        }

        var filesBase = lookup(FilesDirectoryVariable);
        if (filesBase is null)
        {
            error = $"{FilesDirectoryVariable} must be set to an absolute path: the directory below which this pool keeps the plugin files it fetches from the backend.";
            return false;
        }

        if (!Path.IsPathFullyQualified(filesBase))
        {
            error = $"{FilesDirectoryVariable} must be an absolute path.";
            return false;
        }

        if (!PoolSiloEndpointSettings.TryRead(lookup, out var silo, out error)
            || !PoolHealthSettings.TryRead(lookup, silo, out var health, out error)
            || !NativePluginSettings.TryRead(lookup, out var native, out error)
            || !PythonSettings.TryRead(lookup, poolId, filesBase, out var python, out error))
        {
            return false;
        }

        settings = new PoolConnectSettings(poolId, url, token, PoolFileDirectory.Resolve(poolId, filesBase), silo, health, native, python);
        return true;
    }

    internal static bool IsPoolId(string value) => PoolIdPattern().IsMatch(value);

    [GeneratedRegex(PoolIdShape)]
    private static partial Regex PoolIdPattern();

    public override string ToString() => $"Pool {PoolId} at {Url.Scheme}://{Url.Authority}";

    private static bool TryReadUrl(string? value, [NotNullWhen(true)] out Uri? url)
    {
        url = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        var scheme = parsed.Scheme switch
        {
            "ws" or "http" => Uri.UriSchemeHttp,
            "wss" or "https" => Uri.UriSchemeHttps,
            _ => null,
        };
        if (scheme is null)
        {
            return false;
        }

        url = new UriBuilder(parsed) { Scheme = scheme }.Uri;
        return true;
    }

    private static bool TryReadToken(Func<string, string?> lookup, Func<string, string?> readFile, [NotNullWhen(true)] out string? token, [NotNullWhen(false)] out string? error)
    {
        token = null;
        var direct = lookup(TokenVariable);
        var file = lookup(TokenFileVariable);
        if (direct is not null && file is not null)
        {
            error = $"{TokenVariable} and {TokenFileVariable} are both set; set exactly one of them.";
            return false;
        }

        if (direct is null && file is null)
        {
            error = $"One of {TokenVariable} and {TokenFileVariable} must be set.";
            return false;
        }

        var source = direct is not null ? TokenVariable : TokenFileVariable;
        var value = direct ?? ReadFile(file!, readFile);
        if (value is null)
        {
            error = $"{TokenFileVariable} names a file that cannot be read.";
            return false;
        }

        if (value.Length == 0)
        {
            error = $"{source} holds an empty token.";
            return false;
        }

        if (value.Any(character => character is < FirstVisibleAscii or > LastVisibleAscii))
        {
            error = $"{source} holds a token with a character that cannot travel in an HTTP header.";
            return false;
        }

        token = value;
        error = null;
        return true;
    }

    private static string? ReadFile(string path, Func<string, string?> readFile)
    {
        var content = readFile(path);
        if (content is null)
        {
            return null;
        }

        if (content.EndsWith("\r\n", StringComparison.Ordinal))
        {
            return content[..^2];
        }

        return content.EndsWith('\n') ? content[..^1] : content;
    }
}
