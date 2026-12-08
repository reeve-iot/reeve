using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSignatureVerifierMlDsaTests : IDisposable
{
    private const string Entry = "Plugin.dll";
    private const string Framework = "net11.0";
    private readonly string layer = Directory.CreateTempSubdirectory("mldsa-verifier").FullName;
    private readonly MlDsaTestKey key = new();
    private readonly MlDsaTestKey other = new();

    public void Dispose()
    {
        key.Dispose();
        other.Dispose();
        Directory.Delete(layer, recursive: true);
    }

    private string BuildDirectory => Path.Combine(layer, Framework);

    private string EntryPath => Path.Combine(BuildDirectory, Entry);

    private string UnsignedManifest(string? extra = null) =>
        $"{{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"builds\":[{{\"targetFramework\":\"{Framework}\",\"sha256\":\"{new string('a', 64)}\",\"minSdkVersion\":\"1.4.0\"{extra}}}]}}";

    private string WriteBuild()
    {
        Directory.CreateDirectory(BuildDirectory);
        File.WriteAllText(EntryPath, "entry");
        File.WriteAllText(Path.Combine(BuildDirectory, "Dependency.dll"), "dependency");
        return UnsignedManifest();
    }

    private static string WithSignature(string manifest, string signature)
    {
        var node = JsonNode.Parse(manifest)!.AsObject();
        node["builds"]![0]!["signature"] = signature;
        return node.ToJsonString();
    }

    private SignatureVerificationResult VerifyBuild(string manifest, string? signature, params SigningKeyCandidate[] candidates) =>
        PluginSignatureVerifier.VerifyBuild(EntryPath, manifest, Framework, signature, null, candidates);

    [Fact]
    public void A_build_signed_in_the_v2_payload_by_a_trusted_key_is_verified_and_names_the_key()
    {
        var manifest = WriteBuild();
        var signature = key.SignBuild(manifest, Framework, BuildDirectory, Entry);

        var result = VerifyBuild(WithSignature(manifest, signature), signature, key.Candidate());

        result.Status.Should().Be(SignatureStatus.Verified);
        result.VerifyingPublicKeyMlDsa65.Should().Be(key.PublicKeyBase64);
    }

    [Fact]
    public void A_manifest_that_is_not_valid_json_is_refused_as_an_invalid_manifest_and_never_throws()
    {
        WriteBuild();
        var signature = key.SignBuild(UnsignedManifest(), Framework, BuildDirectory, Entry);

        var result = VerifyBuild("{not json", signature, key.Candidate());

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be(PluginSignatureVerifier.ManifestInvalid);
    }

    [Fact]
    public void A_build_signed_by_a_key_nobody_trusts_is_refused_with_a_positive_control_for_the_trusted_one()
    {
        var manifest = WriteBuild();
        var signature = other.SignBuild(manifest, Framework, BuildDirectory, Entry);

        VerifyBuild(manifest, signature, key.Candidate()).Status.Should().Be(SignatureStatus.VerificationFailed);
        VerifyBuild(manifest, signature, key.Candidate(), other.Candidate()).Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void An_ed25519_signature_is_refused_with_its_own_reason()
    {
        var manifest = WriteBuild();
        var ed25519Signature = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

        var result = VerifyBuild(manifest, ed25519Signature, key.Candidate());

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be(PluginSignatureVerifier.Ed25519Signature);
    }

    [Fact]
    public void A_signature_over_the_v1_payload_is_refused()
    {
        var manifest = WriteBuild();
        var v1 = key.SignBuildV1(BuildDirectory, Entry);

        var result = VerifyBuild(manifest, v1, key.Candidate());

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be(PluginSignatureVerifier.SignatureInvalid);
    }

    [Fact]
    public void A_manifest_changed_after_signing_is_refused()
    {
        var manifest = WriteBuild();
        var signature = key.SignBuild(manifest, Framework, BuildDirectory, Entry);
        var tampered = JsonNode.Parse(WithSignature(manifest, signature))!.AsObject();
        tampered["version"] = "9.9.9";

        var result = VerifyBuild(tampered.ToJsonString(), signature, key.Candidate());

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        VerifyBuild(WithSignature(manifest, signature), signature, key.Candidate()).Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void A_manifest_changed_after_the_signer_declared_its_digest_is_refused_as_a_manifest_mismatch()
    {
        var manifest = WriteBuild();
        var declared = JsonNode.Parse(manifest)!.AsObject();
        declared["builds"]![0]!["manifestSha256"] = PluginManifestDigest.Compute(manifest, Framework);
        var signature = key.SignBuild(declared.ToJsonString(), Framework, BuildDirectory, Entry);
        declared["version"] = "9.9.9";

        var result = VerifyBuild(declared.ToJsonString(), signature, key.Candidate());

        result.Reason.Should().Be(PluginSignatureVerifier.ManifestMismatch);
    }

    [Fact]
    public void A_file_of_the_build_changed_after_signing_is_refused()
    {
        var manifest = WriteBuild();
        var signature = key.SignBuild(manifest, Framework, BuildDirectory, Entry);
        File.WriteAllText(Path.Combine(BuildDirectory, "Dependency.dll"), "dependency!");

        VerifyBuild(manifest, signature, key.Candidate()).Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_signature_changed_by_one_byte_is_refused()
    {
        var manifest = WriteBuild();
        var bytes = Convert.FromBase64String(key.SignBuild(manifest, Framework, BuildDirectory, Entry));
        bytes[100] ^= 1;

        VerifyBuild(manifest, Convert.ToBase64String(bytes), key.Candidate()).Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_build_without_a_signature_or_without_a_key_is_unsigned_and_never_throws()
    {
        var manifest = WriteBuild();

        VerifyBuild(manifest, null, key.Candidate()).Status.Should().Be(SignatureStatus.Unsigned);
        VerifyBuild(manifest, key.SignBuild(manifest, Framework, BuildDirectory, Entry)).Status.Should().Be(SignatureStatus.Unsigned);
    }

    [Theory]
    [InlineData("not base64 at all !!")]
    [InlineData("AAAA")]
    public void A_malformed_signature_is_refused_without_throwing(string signature)
    {
        var result = VerifyBuild(WriteBuild(), signature, key.Candidate());

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_key_that_is_not_an_ml_dsa_65_key_is_refused_as_an_invalid_key()
    {
        var manifest = WriteBuild();
        var signature = key.SignBuild(manifest, Framework, BuildDirectory, Entry);
        var ed25519Key = new SigningKeyCandidate(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), null);

        var result = VerifyBuild(manifest, signature, ed25519Key);

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be(PluginSignatureVerifier.KeyInvalid);
    }

    [Fact]
    public void A_platform_without_ml_dsa_fails_verification_with_its_own_reason_even_for_a_good_signature()
    {
        var manifest = WriteBuild();
        var signature = key.SignBuild(manifest, Framework, BuildDirectory, Entry);

        var unsupported = PluginSignatureVerifier.VerifyBuild(
            EntryPath, manifest, Framework, signature, null, [key.Candidate()], platformSupported: () => false);
        var supported = PluginSignatureVerifier.VerifyBuild(
            EntryPath, manifest, Framework, signature, null, [key.Candidate()], platformSupported: () => true);

        unsupported.Status.Should().Be(SignatureStatus.VerificationFailed);
        unsupported.Reason.Should().Be(PluginSignatureVerifier.PlatformUnsupported);
        PluginSignatureVerifier.JudgesArtifact(unsupported.Reason).Should().BeFalse();
        supported.Status.Should().Be(SignatureStatus.Verified);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public void Enforcement_refuses_to_start_on_a_platform_without_ml_dsa_and_only_then(bool requireNative, bool requireWasm, bool startsAnyway)
    {
        var options = new PluginsOptions { RequireSignature = requireNative, RequireSignatureWasm = requireWasm };

        var withoutMlDsa = new PluginsOptionsValidator(() => false).Validate(null, options);
        var withMlDsa = new PluginsOptionsValidator(() => true).Validate(null, options);

        withoutMlDsa.Succeeded.Should().Be(startsAnyway);
        withMlDsa.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void A_single_file_artefact_is_verified_over_the_file_hash_and_its_manifest()
    {
        var path = Path.Combine(layer, "module.wasm");
        File.WriteAllText(path, "wasm");
        var manifest = "{\"pluginTypeId\":\"w\",\"loader\":\"wasm\",\"version\":\"1.0.0\"}";
        var signature = key.SignSingleFile(manifest, path);

        PluginSignatureVerifier.Verify(path, manifest, signature, null, [key.Candidate()]).Status.Should().Be(SignatureStatus.Verified);
        PluginSignatureVerifier.Verify(path, manifest.Replace("1.0.0", "2.0.0"), signature, null, [key.Candidate()])
            .Status.Should().Be(SignatureStatus.VerificationFailed);

        File.WriteAllText(path, "wasm!");
        PluginSignatureVerifier.Verify(path, manifest, signature, null, [key.Candidate()]).Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_build_payload_does_not_verify_as_a_single_file_payload()
    {
        var manifest = WriteBuild();
        var buildSignature = key.SignBuild(manifest, Framework, BuildDirectory, Entry);

        PluginSignatureVerifier.Verify(EntryPath, manifest, buildSignature, null, [key.Candidate()])
            .Status.Should().Be(SignatureStatus.VerificationFailed);
    }
}
