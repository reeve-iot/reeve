using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;
using Reeve.Domain.Entities;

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

    public static SignatureVerificationResult Verify(
        string dllPath,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        try
        {
            if (candidates is null || !candidates.Any(c => c.Pinned || c.AcceptsSigner(manifestSignedBy)))
                return new SignatureVerificationResult(SignatureStatus.Unsigned, KeyNotConfigured);

            if (string.IsNullOrWhiteSpace(manifestSignature))
                return new SignatureVerificationResult(SignatureStatus.Unsigned, "missing_signature");

            byte[] signatureBytes;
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

            string hexHash;
            try
            {
                hexHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dllPath))).ToLowerInvariant();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SignatureVerificationResult(SignatureStatus.VerificationFailed, ArtifactUnreadable);
            }
            var payload = Encoding.UTF8.GetBytes(hexHash);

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

            return new SignatureVerificationResult(
                SignatureStatus.VerificationFailed,
                !anyTried && anyLabelMismatch ? "key_mismatch" : "signature_invalid");
        }
        catch (Exception)
        {
            return new SignatureVerificationResult(SignatureStatus.VerificationFailed, "signature_invalid");
        }
    }
}

internal sealed record SignatureVerificationResult(
    SignatureStatus Status,
    string? Reason,
    string? VerifyingPublicKeyEd25519 = null);
