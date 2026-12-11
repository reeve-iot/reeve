namespace Reeve.Domain.Entities;

public sealed class PluginInstallation
{
    private PluginInstallation() { }

    public PluginInstallation(Guid repositoryId, string pluginTypeId, string installedVersion,
        Guid installedByUserId, DateTimeOffset installedUtc)
    {
        if (repositoryId == Guid.Empty)
        {
            throw new ArgumentException("Repository id is required.", nameof(repositoryId));
        }
        if (repositoryId == PluginGrant.BundledRepositoryId)
        {
            throw new ArgumentException("A bundled plugin has no installation row.", nameof(repositoryId));
        }
        RepositoryId = repositoryId;
        PluginTypeId = PluginTypeIdForm.Require(pluginTypeId, nameof(pluginTypeId));
        InstalledVersion = NormalizeRequired(installedVersion, nameof(installedVersion));
        InstalledByUserId = installedByUserId;
        InstalledUtc = installedUtc;
        UpdatedAtUtc = installedUtc;
    }

    public Guid Id { get; private set; } = Guid.NewGuid();

    public Guid RepositoryId { get; private set; }

    public string PluginTypeId { get; private set; } = null!;

    public string InstalledVersion { get; private set; } = null!;

    public Guid InstalledByUserId { get; private set; }

    public DateTimeOffset InstalledUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public SignatureStatus SignatureStatus { get; private set; } = SignatureStatus.Unknown;

    public string? VerifyingPublicKeyMlDsa65 { get; private set; }

    public void SetSignature(SignatureStatus status, string? verifyingPublicKey)
    {
        SignatureStatus = status;
        VerifyingPublicKeyMlDsa65 = status == SignatureStatus.Verified ? verifyingPublicKey : null;
    }

    public string? StagedSignatureVersion { get; private set; }

    public SignatureStatus StagedSignatureStatus { get; private set; } = SignatureStatus.Unknown;

    public string? StagedVerifyingPublicKeyMlDsa65 { get; private set; }

    public void StageSignature(string version, SignatureStatus status, string? verifyingPublicKey)
    {
        StagedSignatureVersion = NormalizeRequired(version, nameof(version));
        StagedSignatureStatus = status;
        StagedVerifyingPublicKeyMlDsa65 = status == SignatureStatus.Verified ? verifyingPublicKey : null;
    }

    public bool TryAdoptStagedSignature()
    {
        if (StagedSignatureVersion is null
            || !string.Equals(StagedSignatureVersion, InstalledVersion, StringComparison.Ordinal))
        {
            return false;
        }

        SetSignature(StagedSignatureStatus, StagedVerifyingPublicKeyMlDsa65);
        StagedSignatureVersion = null;
        StagedSignatureStatus = SignatureStatus.Unknown;
        StagedVerifyingPublicKeyMlDsa65 = null;
        return true;
    }

    public string? ArtifactSha256 { get; private set; }

    public string? ArtifactManifestJson { get; private set; }

    public void SetArtifactSnapshot(string? artifactSha256, string? artifactManifestJson)
    {
        ArtifactSha256 = NormalizeDigest(artifactSha256);
        ArtifactManifestJson = string.IsNullOrWhiteSpace(artifactManifestJson) ? null : artifactManifestJson.Trim();
    }

    public void SetInstalledVersion(string installedVersion, DateTimeOffset updatedAtUtc)
    {
        InstalledVersion = NormalizeRequired(installedVersion, nameof(installedVersion));
        UpdatedAtUtc = updatedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException($"{paramName} is required.", paramName) : value.Trim();

    private static string? NormalizeDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }
        var value = digest.Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["sha256:".Length..];
        }
        return value.ToLowerInvariant();
    }
}
