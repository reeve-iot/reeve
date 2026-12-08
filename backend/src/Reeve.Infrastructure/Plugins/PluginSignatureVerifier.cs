using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.PluginPackaging;
using SdkSignatureVerifier = Reeve.PluginPackaging.PluginSignatureVerifier;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginSignatureVerifier
{
    public const string ArtifactUnreadable = "artifact_unreadable";

    public const string KeyNotConfigured = "key_not_configured";

    public const string SigningInfoMissing = "signing_info_missing";

    public const string SigningInfoUnavailable = "signing_info_unavailable";

    public const string BuildUnhashable = "build_unhashable";

    public const string PlatformUnsupported = "ml_dsa_unsupported";

    public const string Ed25519Signature = "signature_ed25519_unsupported";

    public const string SignatureInvalid = "signature_invalid";

    public const string ManifestMismatch = "manifest_mismatch";

    public const string ManifestInvalid = "manifest_invalid";

    public const string KeyInvalid = "key_invalid";

    public const string FlatLayerNotSingleFile = "flat_layer_not_single_file";

    private const int Ed25519SignatureLength = 64;

    public static bool JudgesArtifact(string? reason) =>
        reason is not (KeyNotConfigured or ArtifactUnreadable or SigningInfoMissing or SigningInfoUnavailable or PlatformUnsupported);

    public static SignatureVerificationResult Verify(
        string artifactPath,
        string manifestJson,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        Func<bool>? platformSupported = null)
    {
        try
        {
            if (Precheck(manifestSignature, manifestSignedBy, candidates, platformSupported) is { } early)
                return early;

            string digest;
            try
            {
                using var stream = File.OpenRead(artifactPath);
                digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SignatureVerificationResult(SignatureStatus.VerificationFailed, ArtifactUnreadable);
            }

            return VerifySingleFileDigest(digest, manifestJson, manifestSignature, manifestSignedBy, candidates, platformSupported);
        }
        catch (Exception)
        {
            return new SignatureVerificationResult(SignatureStatus.VerificationFailed, SignatureInvalid);
        }
    }

    internal static SignatureVerificationResult VerifySingleFileDigest(
        string sha256Hex,
        string manifestJson,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        Func<bool>? platformSupported = null) =>
        Precheck(manifestSignature, manifestSignedBy, candidates, platformSupported)
        ?? VerifyAgainstCandidates(
            key => SdkSignatureVerifier.VerifySingleFile(key, sha256Hex, manifestJson, manifestSignature!.Trim()),
            manifestSignedBy, candidates);

    internal static SignatureVerificationResult VerifyBuildDigest(
        string buildDigest,
        string manifestJson,
        string? targetFramework,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        Func<bool>? platformSupported = null) =>
        Precheck(manifestSignature, manifestSignedBy, candidates, platformSupported)
        ?? VerifyAgainstCandidates(
            key => SdkSignatureVerifier.VerifyBuild(key, buildDigest, manifestJson, targetFramework ?? "", manifestSignature!.Trim()),
            manifestSignedBy, candidates);

    public static SignatureVerificationResult VerifyBuild(
        string entryPath,
        string manifestJson,
        string? targetFramework,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        Func<bool>? platformSupported = null)
    {
        try
        {
            if (Precheck(manifestSignature, manifestSignedBy, candidates, platformSupported) is { } early)
                return early;

            var fullEntry = Path.GetFullPath(entryPath);
            string digest;
            try
            {
                var listing = PluginBuildDigest.Compute(Path.GetDirectoryName(fullEntry)!, Path.GetFileName(fullEntry));
                if (string.IsNullOrEmpty(targetFramework))
                {
                    if (!listing.EntryOnly)
                        return new SignatureVerificationResult(SignatureStatus.VerificationFailed, FlatLayerNotSingleFile);
                    var fileHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullEntry))).ToLowerInvariant();
                    return VerifySingleFileDigest(fileHash, manifestJson, manifestSignature, manifestSignedBy, candidates, platformSupported);
                }

                digest = listing.Digest;
            }
            catch (PluginBuildDigestException)
            {
                return new SignatureVerificationResult(SignatureStatus.VerificationFailed, BuildUnhashable);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SignatureVerificationResult(SignatureStatus.VerificationFailed, ArtifactUnreadable);
            }

            return VerifyBuildDigest(digest, manifestJson, targetFramework, manifestSignature, manifestSignedBy, candidates, platformSupported);
        }
        catch (Exception)
        {
            return new SignatureVerificationResult(SignatureStatus.VerificationFailed, SignatureInvalid);
        }
    }

    private static SignatureVerificationResult? Precheck(
        string? manifestSignature, string? manifestSignedBy, IReadOnlyList<SigningKeyCandidate> candidates,
        Func<bool>? platformSupported)
    {
        if (candidates is null || !candidates.Any(c => c.Pinned || c.AcceptsSigner(manifestSignedBy)))
            return new SignatureVerificationResult(SignatureStatus.Unsigned, KeyNotConfigured);

        if (string.IsNullOrWhiteSpace(manifestSignature))
            return new SignatureVerificationResult(SignatureStatus.Unsigned, "missing_signature");

        if (!(platformSupported ?? (() => SdkSignatureVerifier.IsSupported))())
            return new SignatureVerificationResult(SignatureStatus.VerificationFailed, PlatformUnsupported);

        return IsEd25519Signature(manifestSignature.Trim())
            ? new SignatureVerificationResult(SignatureStatus.VerificationFailed, Ed25519Signature)
            : null;
    }

    public static bool TryStripRetiredAlgorithmSignatures(string? manifestJson, out string stripped)
    {
        stripped = manifestJson ?? "";
        if (string.IsNullOrWhiteSpace(manifestJson))
            return false;
        try
        {
            if (JsonNode.Parse(manifestJson) is not JsonObject root)
                return false;
            var holders = root["builds"] is JsonArray builds ? builds.OfType<JsonObject>().ToList() : [root];
            var found = false;
            foreach (var holder in holders)
            {
                if (holder["signature"] is JsonValue value
                    && value.TryGetValue<string>(out var signature)
                    && IsEd25519Signature(signature.Trim()))
                {
                    holder.Remove("signature");
                    found = true;
                }
            }

            if (found)
                stripped = root.ToJsonString();
            return found;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsEd25519Signature(string signature)
    {
        var buffer = new byte[signature.Length / 4 * 3 + 3];
        return Convert.TryFromBase64String(signature, buffer, out var written) && written == Ed25519SignatureLength;
    }

    private static SignatureVerificationResult VerifyAgainstCandidates(
        Func<string, PluginSignatureResult> verify, string? manifestSignedBy, IReadOnlyList<SigningKeyCandidate> candidates)
    {
        var anyTried = false;
        var anyLabelMismatch = false;
        var anyInvalidKey = false;

        foreach (var candidate in candidates)
        {
            if (!candidate.AcceptsSigner(manifestSignedBy))
            {
                anyLabelMismatch = true;
                continue;
            }

            var key = candidate.PublicKeyMlDsa65.Trim();
            var outcome = verify(key);
            switch (outcome.Status)
            {
                case PluginSignatureStatus.Valid:
                    return new SignatureVerificationResult(SignatureStatus.Verified, null, key);
                case PluginSignatureStatus.InvalidPublicKey:
                    anyInvalidKey = true;
                    continue;
                case PluginSignatureStatus.Unsupported:
                    return new SignatureVerificationResult(SignatureStatus.VerificationFailed, PlatformUnsupported);
                case PluginSignatureStatus.ManifestMismatch:
                    return new SignatureVerificationResult(SignatureStatus.VerificationFailed, ManifestMismatch);
                case PluginSignatureStatus.InvalidManifest:
                    return new SignatureVerificationResult(SignatureStatus.VerificationFailed, ManifestInvalid);
                default:
                    anyTried = true;
                    break;
            }
        }

        return new SignatureVerificationResult(
            SignatureStatus.VerificationFailed,
            anyTried ? SignatureInvalid
            : anyInvalidKey ? KeyInvalid
            : anyLabelMismatch ? "key_mismatch"
            : SignatureInvalid);
    }
}

internal sealed record SignatureVerificationResult(
    SignatureStatus Status,
    string? Reason,
    string? VerifyingPublicKeyMlDsa65 = null);
