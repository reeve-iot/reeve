namespace Reeve.Infrastructure.Plugins.Catalogue;

internal static class NativePluginRefusals
{
    public const string ManifestMissing = "manifest_missing";
    public const string DeclarationMissing = "declaration_missing";
    public const string InvalidDeclaration = "invalid_declaration";
    public const string DeclarationMismatch = "declaration_mismatch";
    public const string AssemblyMissing = "assembly_missing";
    public const string NothingDeclared = "nothing_declared";
    public const string NoFactoryDeclared = "no_factory_declared";
    public const string BlockDeclarationRefused = "block_declaration_refused";
    public const string EntryDllMissing = "entry_dll_missing";
    public const string NotManagedAssembly = "not_a_managed_assembly";
    public const string SignatureRejected = "signature_rejected";
    public const string NoInstallRecord = "no_install_record";
    public const string PinnedVersionMissing = "pinned_version_missing";

    public static string Occurrence(string code, string problem) => $"{code}: {problem}";

    public static string ManifestMissingProblem(string fileName) =>
        $"The plugin assembly '{fileName}' has no reeve-plugin.json beside it and is not loaded. Pack the plugin with reeve-plugindev.";

    public static string ManifestNotFoundProblem(string fileName) =>
        $"The plugin assembly '{fileName}' belongs to no installed plugin version: no reeve-plugin.json owns it, so it is not loaded. Reinstall the plugin.";

    public static string DeclarationMissingProblem(string pluginTypeId, string? version) =>
        $"The plugin {Named(pluginTypeId, version)} was packed without its declaration. Update it to a release packed with Reeve.PluginDev 1.3.0 or later.";

    public static string DeclarationMismatchProblem(string pluginTypeId, string? version, string memberPath) =>
        $"The plugin {Named(pluginTypeId, version)} does not match its manifest at {memberPath}. Reinstall or update the plugin.";

    public static string AssemblyMissingProblem(string pluginTypeId, string? version) =>
        $"The installed assembly of the plugin {Named(pluginTypeId, version)} is missing. Reinstall the plugin.";

    public static string EntryDllMissingProblem(string entryPath, string pluginTypeId, string? version) =>
        $"The entry assembly '{System.IO.Path.GetFileName(entryPath)}' of the plugin {Named(pluginTypeId, version)} is missing. Reinstall the plugin.";

    public static string NothingDeclaredProblem(string pluginTypeId) =>
        $"The plugin '{pluginTypeId}' declares no plugin type, block, trigger or alert subscriber.";

    public static string BlockDeclarationRefusedProblem(string pluginTypeId, string? version, IEnumerable<(string BlockTypeId, string Reason)> blocks) =>
        $"The plugin {Named(pluginTypeId, version)} declares the workflow block(s) [{string.Join("; ", blocks.Select(block => $"{block.BlockTypeId} ({block.Reason})"))}], which this host's workflow library refuses. Ask its author for a build against this host's workflow library.";

    public static string PartsRefusedProblem(string pluginTypeId, string? version, IEnumerable<string> refusals) =>
        $"The plugin {Named(pluginTypeId, version)} declares a trigger type or alert subscriber that this host refuses [{string.Join("; ", refusals)}]. Ask its author for a build that declares them correctly.";

    public static string NoFactoryDeclaredProblem(string pluginTypeId, string? version) =>
        $"The plugin {Named(pluginTypeId, version)} declares no plugin type that runs instances.";

    public static string NotManagedAssemblyProblem(string pluginTypeId, string? version) =>
        $"The installed assembly of the plugin {Named(pluginTypeId, version)} is not a valid .NET assembly. Reinstall the plugin.";

    public static string SignatureRejectedProblem(string pluginTypeId, string? version) =>
        $"The signature of the plugin {Named(pluginTypeId, version)} was rejected. Reinstall or update the plugin from a trusted repository.";

    public static string SigningInfoUnavailableProblem(string pluginTypeId, string? version) =>
        $"The signature of the plugin {Named(pluginTypeId, version)} could not be checked because its install record could not be read. Try again.";

    public static string NoInstallRecordProblem(string pluginTypeId) =>
        $"The plugin '{pluginTypeId}' has no install record and is not loaded. Install the plugin again from its repository.";

    public static string PinnedVersionMissingProblem(string pluginTypeId, string pinnedVersion) =>
        $"The install record of the plugin '{pluginTypeId}' pins version {pinnedVersion}, which this node's plugin volume does not hold. Reinstall the pinned version.";

    public static string? CodeOf(string occurrence)
    {
        var separator = SeparatorOf(occurrence);
        return separator > 0 ? occurrence[..separator] : null;
    }

    public static string ProblemOf(string occurrence)
    {
        var separator = SeparatorOf(occurrence);
        return separator > 0 ? occurrence[(separator + 2)..] : occurrence;
    }

    private static int SeparatorOf(string occurrence)
    {
        var separator = occurrence.IndexOf(": ", StringComparison.Ordinal);
        return separator > 0 && occurrence.AsSpan(0, separator).IndexOfAnyExcept(CodeCharacters) < 0 ? separator : -1;
    }

    private static readonly System.Buffers.SearchValues<char> CodeCharacters =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyz_");

    private static string Named(string pluginTypeId, string? version) =>
        string.IsNullOrWhiteSpace(version) ? $"'{pluginTypeId}'" : $"'{pluginTypeId}' {version}";
}
