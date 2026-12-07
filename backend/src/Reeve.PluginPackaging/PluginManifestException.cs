namespace Reeve.PluginPackaging;

public sealed class PluginManifestException(string reason, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Reason { get; } = reason;
}

public static class PluginManifestReasons
{
    public const string InvalidManifest = "invalid_manifest";

    public const string InvalidBuild = "invalid_build";

    public const string InvalidAssetName = "invalid_asset_name";

    public const string InvalidSha256 = "invalid_sha256";

    public const string UnsupportedAbi = "unsupported_abi";
}
