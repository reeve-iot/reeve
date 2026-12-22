namespace Reeve.Infrastructure.Plugins.Catalogue;

internal static class NativePluginRefusals
{
    public const string DeclarationMismatch = "declaration_mismatch";
    public const string NothingDeclared = "nothing_declared";
    public const string BlockDeclarationRefused = "block_declaration_refused";
    public const string SignatureRejected = "signature_rejected";
    public const string ReservedTypeId = "reserved_plugin_type_id";
    public const string NotStored = "not_stored";
    public const string ManifestUnreadable = "manifest_unreadable";

    public static string Occurrence(string code, string problem) => $"{code}: {problem}";

    public static string DeclarationMismatchProblem(string pluginTypeId, string? version, string memberPath) =>
        $"The plugin {Named(pluginTypeId, version)} does not match its manifest at {memberPath}. Reinstall or update the plugin.";

    public static string NothingDeclaredProblem(string pluginTypeId) =>
        $"The plugin '{pluginTypeId}' declares no plugin type, block or alert subscriber.";

    public static string BlockDeclarationRefusedProblem(string pluginTypeId, string? version, IEnumerable<(string BlockTypeId, string Reason)> blocks) =>
        $"The plugin {Named(pluginTypeId, version)} declares the workflow block(s) [{string.Join("; ", blocks.Select(block => $"{block.BlockTypeId} ({block.Reason})"))}], which this host's workflow library refuses. Ask its author for a build against this host's workflow library.";

    public static string PartsRefusedProblem(string pluginTypeId, string? version, IEnumerable<string> refusals) =>
        $"The plugin {Named(pluginTypeId, version)} declares an alert subscriber that this host refuses [{string.Join("; ", refusals)}]. Ask its author for a build that declares them correctly.";

    public static string SignatureRejectedProblem(string pluginTypeId, string? version) =>
        $"The signature of the plugin {Named(pluginTypeId, version)} is not verified, and this installation loads only plugins with a verified signature. Install the plugin again from a trusted repository.";

    public static string ReservedTypeIdProblem(string pluginTypeId) =>
        $"The plugin type '{pluginTypeId}' is reserved and is not registered. Rename the plugin type and install it again.";

    public static string NotStoredProblem(string pluginTypeId, string? version) =>
        $"The install record of the plugin {Named(pluginTypeId, version)} holds no package digest or no manifest, so the plugin cannot be loaded. Install the plugin again.";

    public static string ManifestUnreadableProblem(string pluginTypeId, string? version) =>
        $"The stored manifest of the plugin {Named(pluginTypeId, version)} cannot be read as the manifest of this plugin. Install the plugin again.";

    private static string Named(string pluginTypeId, string? version) =>
        string.IsNullOrWhiteSpace(version) ? $"'{pluginTypeId}'" : $"'{pluginTypeId}' {version}";
}
