namespace Reeve.Application.Plugins.Validation;

public interface IPluginPreflightValidator
{
    Task<PreflightValidationResult> ValidateAsync(
        string assemblyPath,
        PreflightManifest manifest,
        string hostVersion,
        CancellationToken ct);
}

public sealed record PreflightManifest(
    string PluginTypeId,
    IReadOnlyCollection<string> Capabilities,
    string? MinBackendVersion)
{
    public bool AcceptsBootOnlyParts { get; init; }
}

public abstract record PreflightValidationResult
{
    private PreflightValidationResult() { }

    public sealed record Success : PreflightValidationResult
    {
        public static readonly Success Instance = new();
    }

    public sealed record Failure(PreflightValidationFailure Reason) : PreflightValidationResult;
}

public sealed record PreflightValidationFailure(string Code, IReadOnlyList<string> Details)
{
    public static class Codes
    {
        public const string FactoryMissing = "preflight_factory_missing";

        public const string FactoryDuplicate = "preflight_factory_duplicate";

        public const string TypeMismatch = "preflight_type_mismatch";

        public const string CapabilityMismatch = "preflight_capability_mismatch";

        public const string MinBackendVersionFail = "preflight_min_backend_version_fail";

        public const string AssemblyUnreadable = "preflight_assembly_unreadable";

        public const string AssemblyMissing = "preflight_assembly_missing";

        public const string HostTypeMissing = "preflight_host_type_missing";

        public const string PaddedTypeId = "preflight_padded_plugin_type_id";

        public const string UnroutableTypeId = "preflight_unroutable_plugin_type_id";

        public const string ReservedStorageNamespace = "preflight_reserved_storage_namespace";
    }
}
