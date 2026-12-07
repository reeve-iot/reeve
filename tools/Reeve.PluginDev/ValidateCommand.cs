using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginDev.Declare;
using Reeve.PluginDev.Preflight;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Versioning;

namespace Reeve.PluginDev;

public static class ValidateCommand
{
    public static string DefaultSdkVersion => ToolSdkVersion.Current
        ?? throw new InvalidOperationException("This reeve-plugindev carries a Reeve.PluginAbstractions without a version.");

    public static async Task<int> RunAsync(string[] args, ILogger log, ILoggerFactory loggerFactory)
        => await RunAsync(args, log, loggerFactory, Environment.Version.Major);

    public static async Task<int> RunAsync(
        string[] args, ILogger log, ILoggerFactory loggerFactory, int runtimeMajor)
    {
        var parsed = CommandLineArgs.Parse(args);
        if (parsed.ContainsKey("host-version"))
        {
            log.LogError("--host-version is no longer accepted; pass --sdk-version.");
            return 2;
        }
        var manifestPath = Path.GetFullPath(parsed.Require("manifest"));
        var dllPath = Path.GetFullPath(parsed.Require("dll"));
        var sdkVersion = parsed.GetValueOrDefault("sdk-version") ?? DefaultSdkVersion;

        if (!File.Exists(manifestPath))
        {
            log.LogError("Manifest not found: {Path}", manifestPath);
            return 2;
        }
        if (!File.Exists(dllPath))
        {
            log.LogError("DLL not found: {Path}", dllPath);
            return 2;
        }

        try
        {
            PluginManifestLimits.Refuse(await File.ReadAllTextAsync(manifestPath));
        }
        catch (PluginManifestException ex)
        {
            var tooLarge = new PreflightValidationFailure(ex.Reason, new[] { ex.Message });
            log.LogWarning("Pre-flight rejected: {Code} — {Details}", tooLarge.Code, string.Join("; ", tooLarge.Details));
            Console.WriteLine(JsonSerializer.Serialize(tooLarge));
            return 3;
        }

        PreflightManifest manifest;
        try
        {
            await using var stream = File.OpenRead(manifestPath);
            using var doc = await JsonDocument.ParseAsync(stream);
            var root = doc.RootElement;
            if (CompatibilityManifest.FindUnparseableFloor(root) is { } badFloor)
            {
                var unparseable = new PreflightValidationFailure(
                    PreflightValidationFailure.Codes.MinBackendVersionFail,
                    new[] { $"Manifest {badFloor.Field} '{badFloor.Value}' is not a valid version." });
                log.LogWarning("Pre-flight rejected: {Code} — {Details}", unparseable.Code, string.Join("; ", unparseable.Details));
                Console.WriteLine(JsonSerializer.Serialize(unparseable));
                return 3;
            }
            var choice = NativeBuildChoice.Of(root, runtimeMajor, SemVer.TryParse(sdkVersion, out var asked) ? asked : null);
            if (choice.Refusal is { } selectionRefusal)
            {
                var refusal = selectionRefusal switch
                {
                    PluginBuildRefusal.TargetFrameworkUnsupported => new PreflightValidationFailure(
                        "target_framework_unsupported",
                        new[] { $"Plugin requires .NET {choice.RequiredRuntimeMajor}; this tool runs on .NET {runtimeMajor}." }),
                    PluginBuildRefusal.SdkFloorUnmet => new PreflightValidationFailure(
                        PreflightValidationFailure.Codes.MinBackendVersionFail,
                        new[] { $"No build of this plugin runs on SDK {sdkVersion}; the lowest it requires is {choice.RequiredSdkVersion}." }),
                    _ => new PreflightValidationFailure(
                        "invalid_manifest", NativeEntryUnselectableDetails),
                };
                log.LogWarning("Pre-flight rejected: {Code} — {Details}", refusal.Code, string.Join("; ", refusal.Details));
                Console.WriteLine(JsonSerializer.Serialize(refusal));
                return 3;
            }
            if (choice.Build is { FrameworkMajor: { } selectedMajor } chosen
                && PluginTargetFrameworkReader.Read(dllPath)?.Major != selectedMajor)
            {
                var mismatch = new PreflightValidationFailure(
                    "dll_is_not_the_selected_build",
                    new[] { $"The build this tool selects is {chosen.TargetFramework}; --dll is not a {chosen.TargetFramework} assembly. Validate the selected build's DLL." });
                log.LogWarning("Pre-flight rejected: {Code} — {Details}", mismatch.Code, string.Join("; ", mismatch.Details));
                Console.WriteLine(JsonSerializer.Serialize(mismatch));
                return 3;
            }
            var typeId = root.TryGetProperty("pluginTypeId", out var t) ? (t.GetString() ?? "") : "";
            var min = choice.Build is { TargetFramework: not null } selectedBuild
                ? selectedBuild.Compatibility.MinInclusive?.ToString()
                : NativeBuildChoice.LowestFloorOf(root);
            var caps = new List<string>();
            if (root.TryGetProperty("capabilities", out var capsEl) && capsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in capsEl.EnumerateArray())
                {
                    if (c.ValueKind == JsonValueKind.String) caps.Add(c.GetString() ?? "");
                }
            }
            manifest = new PreflightManifest(typeId, caps, min);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Failed to parse manifest: {Path}", manifestPath);
            return 1;
        }

        if (PluginTypeIdRule.IsPadded(manifest.PluginTypeId))
        {
            var reason = new PreflightValidationFailure(
                PreflightValidationFailure.Codes.PaddedTypeId,
                new[] { $"pluginTypeId '{manifest.PluginTypeId}' has leading or trailing whitespace; the host stores it trimmed and refuses the install." });
            log.LogWarning("Pre-flight rejected: {Code} — {Details}", reason.Code, string.Join("; ", reason.Details));
            Console.WriteLine(JsonSerializer.Serialize(reason));
            return 3;
        }

        if (PluginTypeIdRule.IsUnroutable(manifest.PluginTypeId))
        {
            var reason = new PreflightValidationFailure(
                PreflightValidationFailure.Codes.UnroutableTypeId,
                new[] { $"pluginTypeId '{manifest.PluginTypeId}' contains '/'; every per-type route under api/plugins binds a single path segment, so the host refuses the install." });
            log.LogWarning("Pre-flight rejected: {Code} — {Details}", reason.Code, string.Join("; ", reason.Details));
            Console.WriteLine(JsonSerializer.Serialize(reason));
            return 3;
        }

        if (PluginTypeIdRule.ClaimsReservedStorageNamespace(manifest.PluginTypeId))
        {
            var reason = new PreflightValidationFailure(
                PreflightValidationFailure.Codes.ReservedStorageNamespace,
                new[] { $"pluginTypeId '{manifest.PluginTypeId}' contains ':' or is a dot segment; the type id is the plugin's object-storage namespace and ':' is reserved for the host's own namespaces, so the host refuses the install." });
            log.LogWarning("Pre-flight rejected: {Code} — {Details}", reason.Code, string.Join("; ", reason.Details));
            Console.WriteLine(JsonSerializer.Serialize(reason));
            return 3;
        }

        var (refusedByInstaller, document, isSource) = await InstallerRefusalAsync(manifestPath, dllPath);
        if (refusedByInstaller is not null)
        {
            log.LogWarning("Pre-flight rejected: {Code} — {Details}", refusedByInstaller.Code, string.Join("; ", refusedByInstaller.Details));
            Console.WriteLine(JsonSerializer.Serialize(refusedByInstaller));
            return 3;
        }

        var validator = new PluginPreflightValidator(loggerFactory.CreateLogger<PluginPreflightValidator>(), runtimeMajor);
        var result = await validator.ValidateAsync(dllPath, manifest, sdkVersion, CancellationToken.None);

        switch (result)
        {
            case PreflightValidationResult.Success:
                var sourceWithoutDeclaration = isSource && document!.Declared is null && document.DeclaredProblem is null;
                if (sourceWithoutDeclaration)
                {
                    Console.Error.WriteLine(
                        "The manifest has no declared section. pack or the build writes it, and a host refuses a release without it.");
                }
                else if (DeclarationJudgement(document!) is { } refusedByInstall)
                {
                    log.LogWarning("Declaration rejected: {Code} — {Details}", refusedByInstall.Code, string.Join("; ", refusedByInstall.Details));
                    Console.WriteLine(JsonSerializer.Serialize(refusedByInstall));
                    return 3;
                }

                if (!parsed.ContainsKey("metadata-only") && DeclarationRefusal(dllPath, manifest.PluginTypeId, document!.Declared) is { } refusedByDeclaration)
                {
                    log.LogWarning("Declaration rejected: {Code} — {Details}", refusedByDeclaration.Code, string.Join("; ", refusedByDeclaration.Details));
                    Console.WriteLine(JsonSerializer.Serialize(refusedByDeclaration));
                    return 3;
                }

                log.LogInformation("Pre-flight OK.");
                Console.WriteLine("{\"status\":\"ok\"}");
                return 0;
            case PreflightValidationResult.Failure f:
                log.LogWarning("Pre-flight rejected: {Code} — {Details}", f.Reason.Code, string.Join("; ", f.Reason.Details));
                Console.WriteLine(JsonSerializer.Serialize(f.Reason));
                return 3;
            default:
                Console.Error.WriteLine($"Unexpected validation result: {result.GetType().Name}");
                return 1;
        }
    }

    internal const string DeclarationMismatch = "declaration_mismatch";
    internal const string DeclarationFailed = "declaration_failed";
    private static readonly string[] NativeEntryUnselectableDetails = new[] { "The plugin manifest cannot select a native entry." };

    private static PreflightValidationFailure? DeclarationJudgement(PluginManifestDocument document)
    {
        try
        {
            PluginManifestReader.RefuseDeclarationProblem(document);
            return null;
        }
        catch (PluginManifestException ex)
        {
            return new PreflightValidationFailure(ex.Reason, new[] { ex.Message });
        }
    }

    private static PreflightValidationFailure? DeclarationRefusal(string dllPath, string pluginTypeId, PluginDeclaration? declared)
    {
        PluginDeclaration described;
        try
        {
            described = BuildDeclaration.Describe(dllPath, pluginTypeId, HostClosure.OfThisProcess());
        }
        catch (DeclareException ex)
        {
            return new PreflightValidationFailure(DeclarationFailed, new[] { ex.Message });
        }

        return declared is not null && PluginDeclarations.FirstDifference(described, declared) is { } path
            ? new PreflightValidationFailure(
                DeclarationMismatch, new[] { $"The manifest's declaration differs from the code at {path}. Pack the plugin again." })
            : null;
    }

    internal const string SourceSha256Placeholder = "REPLACED_BY_CI";

    private static bool IsSourceManifest(JsonObject manifest) =>
        !manifest.ContainsKey("builds") && manifest["sha256"] is JsonValue placeholder
            && placeholder.TryGetValue<string>(out var value) && value == SourceSha256Placeholder;

    private static async Task<(PreflightValidationFailure? Refusal, PluginManifestDocument? Document, bool IsSource)> InstallerRefusalAsync(string manifestPath, string dllPath)
    {
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
        var isSource = IsSourceManifest(manifest);
        if (isSource)
        {
            manifest["sha256"] = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(dllPath)));
        }

        try
        {
            return (null, PluginManifestReader.Read(manifest.ToJsonString(), section => Reeve.PluginDeployment.PluginDeploymentRule.Refuse(section, out _)), isSource);
        }
        catch (PluginManifestException ex)
        {
            return (new PreflightValidationFailure(ex.Reason, new[] { ex.Message }), null, isSource);
        }
    }
}
