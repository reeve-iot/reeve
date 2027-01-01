namespace Reeve.Domain.Entities;

public sealed record PluginOperationCandidate(
    string Version,
    SignatureStatus SignatureStatus,
    string? VerifyingPublicKey,
    string? ArtifactSha256,
    string? ArtifactManifestJson,
    IReadOnlyList<string> GrantedCodes,
    IReadOnlyList<string> GrantedDeviceTypes,
    IReadOnlyList<string> GrantedHosts,
    string? ConsentJson);

public enum PluginOperationOutcome
{
    Completed = 0,

    LastStepFailed = 1,

    RolledBack = 2,

    RollbackFailed = 3,

    Abandoned = 4,

    Interrupted = 5,

    Failed = 6,
}
