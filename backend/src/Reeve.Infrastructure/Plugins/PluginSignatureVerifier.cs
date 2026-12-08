using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginSignatureVerifier
{
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;

    public const string ArtifactUnreadable = "artifact_unreadable";

    public const string KeyNotConfigured = "key_not_configured";

    public const string SigningInfoMissing = "signing_info_missing";

    public const string SigningInfoUnavailable = "signing_info_unavailable";

    public static bool JudgesArtifact(string? reason) => reason is not (KeyNotConfigured or ArtifactUnreadable or SigningInfoMissing or SigningInfoUnavailable);

    public static SignatureVerificationResult Verify(
        string dllPath,
        string? manifestSignature,
        string? manifestSignedBy,
        string? repositoryPublicKeyBase64,
        string? repositorySignedByIdentifier)
        => Verify(dllPath, manifestSignature, manifestSignedBy,
            string.IsNullOrWhiteSpace(repositoryPublicKeyBase64)
                ? []
                : [new SigningKeyCandidate(repositoryPublicKeyBase64.Trim(), repositorySignedByIdentifier, Pinned: true)]);

    public const string EntryOnlySignature = "signature_entry_only";

    private const string BuildPayloadPrefix = "reeve-build-v1:";

    public const string BuildUnhashable = "build_unhashable";

    /// <summary>
    /// Verifies a single-file artefact (a WASM module, or a GitHub or GitLab release's one assembly): the signature is
    /// over the lowercase hex SHA-256 of that file.
    /// </summary>
    public static SignatureVerificationResult Verify(
        string dllPath,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        try
        {
            if (Precheck(manifestSignature, manifestSignedBy, candidates, out var signatureBytes) is { } early)
                return early;

            byte[] payload;
            try
            {
                payload = FileHashPayload(dllPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SignatureVerificationResult(SignatureStatus.VerificationFailed, ArtifactUnreadable);
            }

            return VerifyPayloads([payload], signatureBytes!, manifestSignedBy, candidates);
        }
        catch (Exception)
        {
            return new SignatureVerificationResult(SignatureStatus.VerificationFailed, "signature_invalid");
        }
    }

    /// <summary>
    /// Verifies a native build: the signature must cover every file of the build directory the entry assembly sits in
    /// (<see cref="PluginBuildDigest"/>), because the load context resolves dependencies, <c>.deps.json</c> and native
    /// libraries from there. A signature over the entry assembly alone is accepted only when the entry is the build's one
    /// file; beside other files it proves nothing about them, so the build reads <see cref="SignatureStatus.Unsigned"/>
    /// with <see cref="EntryOnlySignature"/>.
    /// </summary>
    public static SignatureVerificationResult VerifyBuild(
        string entryPath,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        try
        {
            if (Precheck(manifestSignature, manifestSignedBy, candidates, out var signatureBytes) is { } early)
                return early;

            var fullEntry = Path.GetFullPath(entryPath);
            PluginBuildListing listing;
            byte[] entryPayload;
            try
            {
                listing = PluginBuildDigest.Compute(Path.GetDirectoryName(fullEntry)!, Path.GetFileName(fullEntry));
                entryPayload = FileHashPayload(fullEntry);
            }
            catch (PluginBuildDigestException)
            {
                return new SignatureVerificationResult(SignatureStatus.VerificationFailed, BuildUnhashable);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SignatureVerificationResult(SignatureStatus.VerificationFailed, ArtifactUnreadable);
            }

            var buildPayload = Encoding.UTF8.GetBytes(BuildPayloadPrefix + listing.Digest);
            if (listing.EntryOnly)
                return VerifyPayloads([buildPayload, entryPayload], signatureBytes!, manifestSignedBy, candidates);

            var result = VerifyPayloads([buildPayload], signatureBytes!, manifestSignedBy, candidates);
            if (result.Status == SignatureStatus.Verified)
                return result;

            return VerifyPayloads([entryPayload], signatureBytes!, manifestSignedBy, candidates).Status == SignatureStatus.Verified
                ? new SignatureVerificationResult(SignatureStatus.Unsigned, EntryOnlySignature)
                : result;
        }
        catch (Exception)
        {
            return new SignatureVerificationResult(SignatureStatus.VerificationFailed, "signature_invalid");
        }
    }

    private static SignatureVerificationResult? Precheck(
        string? manifestSignature, string? manifestSignedBy, IReadOnlyList<SigningKeyCandidate> candidates,
        out byte[]? signatureBytes)
    {
        signatureBytes = null;
        if (candidates is null || !candidates.Any(c => c.Pinned || c.AcceptsSigner(manifestSignedBy)))
            return new SignatureVerificationResult(SignatureStatus.Unsigned, KeyNotConfigured);

        if (string.IsNullOrWhiteSpace(manifestSignature))
            return new SignatureVerificationResult(SignatureStatus.Unsigned, "missing_signature");

        try
        {
            signatureBytes = Convert.FromBase64String(manifestSignature.Trim());
        }
        catch (FormatException)
        {
            return new SignatureVerificationResult(SignatureStatus.VerificationFailed, "signature_invalid");
        }
        if (signatureBytes.Length != 64)
            return new SignatureVerificationResult(SignatureStatus.VerificationFailed, "signature_invalid");
        return null;
    }

    private static byte[] FileHashPayload(string path)
    {
        using var stream = File.OpenRead(path);
        return Encoding.UTF8.GetBytes(Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
    }

    private static SignatureVerificationResult VerifyPayloads(
        IReadOnlyList<byte[]> payloads, byte[] signatureBytes, string? manifestSignedBy, IReadOnlyList<SigningKeyCandidate> candidates)
    {
        var anyTried = false;
        var anyLabelMismatch = false;

        foreach (var candidate in candidates)
        {
            if (!candidate.AcceptsSigner(manifestSignedBy))
            {
                anyLabelMismatch = true;
                continue;
            }

            byte[] publicKeyBytes;
            try
            {
                publicKeyBytes = Convert.FromBase64String(candidate.PublicKeyEd25519.Trim());
            }
            catch (FormatException)
            {
                continue;
            }
            if (publicKeyBytes.Length != 32) continue;

            PublicKey publicKey;
            try
            {
                publicKey = PublicKey.Import(Ed25519, publicKeyBytes, KeyBlobFormat.RawPublicKey);
            }
            catch (Exception)
            {
                continue;
            }

            anyTried = true;
            foreach (var payload in payloads)
            {
                bool isValid;
                try
                {
                    isValid = Ed25519.Verify(publicKey, payload, signatureBytes);
                }
                catch (Exception)
                {
                    continue;
                }

                if (isValid)
                    return new SignatureVerificationResult(
                        SignatureStatus.Verified, null, candidate.PublicKeyEd25519.Trim());
            }
        }

        return new SignatureVerificationResult(
            SignatureStatus.VerificationFailed,
            !anyTried && anyLabelMismatch ? "key_mismatch" : "signature_invalid");
    }
}

internal sealed record SignatureVerificationResult(
    SignatureStatus Status,
    string? Reason,
    string? VerifyingPublicKeyEd25519 = null);
