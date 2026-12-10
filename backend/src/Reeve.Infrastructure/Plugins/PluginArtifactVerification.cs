using Reeve.Application.Plugins;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginArtifactVerification
{
    internal static VerifiedBuilds? VerifyStagedArtifact(
        ManifestDocument manifest, string manifestJson, string stagingDirectory, string stagedPath,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        if (manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm)
        {
            PluginBuildVerifier.RefuseNestedManifests(stagingDirectory);
            if (!PluginArtifactDownloader.IsWasmModule(stagedPath, out var wasmReason))
                throw new PluginInstallFailedException("invalid_module",
                    $"Asset '{manifest.ModuleAssetName}' is not a valid WebAssembly module ({wasmReason}).");
            return null;
        }

        return PluginBuildVerifier.Verify(manifestJson, stagingDirectory, manifest.DllAssetName!, manifest.SignedBy, candidates);
    }

    internal static (SignatureVerificationResult Result, bool Blocks) ResolveInstallSignature(
        string artifactPath,
        bool isWasm,
        string manifestJson,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        bool requireSignature,
        bool requireSignatureWasm)
    {
        var result = isWasm
            ? PluginSignatureVerifier.Verify(artifactPath, manifestJson, manifestSignature, manifestSignedBy, candidates)
            : PluginSignatureVerifier.VerifyBuild(artifactPath, manifestJson, null, manifestSignature, manifestSignedBy, candidates);

        var required = isWasm ? requireSignatureWasm : requireSignature;
        return (result, required && result.Status != SignatureStatus.Verified);
    }

    internal static SignatureStatus PredictSignatureStatus(
        string? manifestSignature, bool hasCandidateKey) =>
        string.IsNullOrEmpty(manifestSignature) || !hasCandidateKey
            ? SignatureStatus.Unsigned
            : PluginSignatureVerifier.IsEd25519Signature(manifestSignature.Trim())
                ? SignatureStatus.VerificationFailed
                : SignatureStatus.Verified;
}
