using Reeve.Application.Plugins;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginArtifactVerification
{
    internal static VerifiedBuilds? VerifyStagedArtifact(
        ManifestDocument manifest, string manifestJson, string stagingDirectory, string stagedPath,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        return PluginBuildVerifier.Verify(manifestJson, stagingDirectory, manifest.EntryAssetName!, manifest.SignedBy, candidates);
    }

    internal static (SignatureVerificationResult Result, bool Blocks) ResolveInstallSignature(
        string artifactPath,
        string manifestJson,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        bool requireSignature)
    {
        var result = PluginSignatureVerifier.VerifyBuild(artifactPath, manifestJson, null, manifestSignature, manifestSignedBy, candidates);
        return (result, requireSignature && result.Status != SignatureStatus.Verified);
    }

    internal static SignatureStatus PredictSignatureStatus(
        string? manifestSignature, bool hasCandidateKey) =>
        string.IsNullOrEmpty(manifestSignature) || !hasCandidateKey
            ? SignatureStatus.Unsigned
            : PluginSignatureVerifier.IsEd25519Signature(manifestSignature.Trim())
                ? SignatureStatus.VerificationFailed
                : SignatureStatus.Verified;
}
