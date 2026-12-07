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

    public const string ManifestTooLarge = "manifest_too_large";

    public const string InvalidDeclaration = "invalid_declaration";

    public const string DeclarationMissing = "declaration_missing";

    public static string DeclarationMissingProblem(string pluginTypeId, string? version) =>
        $"The plugin {(string.IsNullOrWhiteSpace(version) ? $"'{pluginTypeId}'" : $"'{pluginTypeId}' {version}")} was packed without its declaration. Update it to a release packed with Reeve.PluginDev 1.3.0 or later.";
}
