using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using NSec.Cryptography;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSignatureVerifierMultiKeyTests : IDisposable
{
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;

    private readonly string dllPath;
    private readonly Key oldKey;
    private readonly Key newKey;
    private readonly Key strangerKey;

    public PluginSignatureVerifierMultiKeyTests()
    {
        dllPath = Path.Combine(Path.GetTempPath(), $"reeve-sig-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(dllPath, Encoding.UTF8.GetBytes("the verifier only hashes these bytes"));
        oldKey = Create();
        newKey = Create();
        strangerKey = Create();
    }

    public void Dispose()
    {
        oldKey.Dispose(); newKey.Dispose(); strangerKey.Dispose();
        try { File.Delete(dllPath); } catch (IOException) { }
    }

    private static Key Create() => Key.Create(Ed25519, new KeyCreationParameters
    {
        ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
    });

    private static string Pub(Key k) => Convert.ToBase64String(k.PublicKey.Export(KeyBlobFormat.RawPublicKey));

    private string SignWith(Key k)
    {
        var hex = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dllPath))).ToLowerInvariant();
        return Convert.ToBase64String(Ed25519.Sign(k, Encoding.UTF8.GetBytes(hex)));
    }

    private static SigningKeyCandidate Cand(Key k, string? signedBy = null) => new(Pub(k), signedBy);

    private SignatureVerificationResult Verify(string? signature, string? manifestSignedBy,
        params SigningKeyCandidate[] candidates)
        => PluginSignatureVerifier.Verify(dllPath, signature, manifestSignedBy, candidates);

    [Fact]
    public void Reports_which_key_verified_the_release()
    {
        var result = Verify(SignWith(newKey), null, Cand(oldKey), Cand(newKey));

        result.Status.Should().Be(SignatureStatus.Verified);
        result.VerifyingPublicKeyEd25519.Should().Be(Pub(newKey),
            "the detector diffs this between installs to catch a genuine publisher rotation");
    }

    [Fact]
    public void A_release_signed_with_the_previous_key_still_verifies_while_that_key_is_trusted()
    {
        var result = Verify(SignWith(oldKey), null, Cand(oldKey), Cand(newKey));

        result.Status.Should().Be(SignatureStatus.Verified);
        result.VerifyingPublicKeyEd25519.Should().Be(Pub(oldKey));
    }

    [Fact]
    public void A_signature_from_a_key_nobody_trusts_fails()
    {
        var result = Verify(SignWith(strangerKey), null, Cand(oldKey), Cand(newKey));

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.VerifyingPublicKeyEd25519.Should().BeNull("nothing verified it, so nothing may be recorded");
    }

    [Fact]
    public void No_candidates_at_all_is_unsigned_rather_than_failed()
    {
        var result = Verify(SignWith(newKey), null);

        result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Reason.Should().Be("key_not_configured",
            "an operator who configured nothing has not been told their plugin is broken");
    }

    [Fact]
    public void A_manifest_with_no_signature_is_unsigned_even_with_keys_available()
    {
        var result = Verify(null, null, Cand(newKey));

        result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Reason.Should().Be("missing_signature");
    }

    [Fact]
    public void A_label_mismatch_disqualifies_only_that_candidate()
    {
        var result = Verify(SignWith(newKey), "reeve", Cand(oldKey, "someone-else"), Cand(newKey, "reeve"));

        result.Status.Should().Be(SignatureStatus.Verified);
        result.VerifyingPublicKeyEd25519.Should().Be(Pub(newKey));
    }

    [Fact]
    public void When_no_trusted_key_carries_the_releases_signer_label_the_release_is_unsigned_not_failed()
    {
        var result = Verify(SignWith(newKey), "reeve", Cand(newKey, "someone-else"));

        result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Reason.Should().Be("key_not_configured");
    }

    [Fact]
    public void When_a_pinned_key_is_disqualified_by_its_label_the_reason_says_so()
    {
        var result = Verify(SignWith(newKey), "reeve", Cand(newKey, "someone-else") with { Pinned = true });

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be("key_mismatch");
    }

    [Fact]
    public void An_unlabelled_candidate_is_usable_for_any_publisher_label()
    {
        var result = Verify(SignWith(newKey), "reeve", Cand(newKey));

        result.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void A_malformed_candidate_does_not_stop_a_good_one_from_verifying()
    {
        var result = Verify(SignWith(newKey), null,
            new SigningKeyCandidate("not-a-real-key", null), Cand(newKey));

        result.Status.Should().Be(SignatureStatus.Verified,
            "one bad row in the trust list must not disable verification wholesale");
    }

    [Fact]
    public void A_missing_dll_fails_rather_than_throwing()
    {
        var result = PluginSignatureVerifier.Verify(
            Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.dll"),
            SignWith(newKey), null, [Cand(newKey)]);

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
    }
}
