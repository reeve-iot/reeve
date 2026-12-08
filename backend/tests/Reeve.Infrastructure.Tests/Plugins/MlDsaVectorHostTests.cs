using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class MlDsaVectorHostTests
{
    private const string Framework = "net11.0";

    private static string Read(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Plugins", "MlDsaVector", name)).Trim();

    private static SigningKeyCandidate Key => new(Read("public.b64"), null);

    private static string Signature(string manifestJson, bool single)
    {
        var node = JsonNode.Parse(manifestJson)!.AsObject();
        return single ? node["signature"]!.GetValue<string>() : node["builds"]![0]!["signature"]!.GetValue<string>();
    }

    [Fact]
    public void The_sdk_build_vector_verifies_through_the_host_verifier()
    {
        var manifest = Read("manifest.json");

        var result = PluginSignatureVerifier.VerifyBuildDigest(
            Read("digest.txt"), manifest, Framework, Signature(manifest, single: false), null, [Key]);

        result.Status.Should().Be(SignatureStatus.Verified);
        result.VerifyingPublicKeyMlDsa65.Should().Be(Read("public.b64"));
    }

    [Fact]
    public void The_sdk_single_file_vector_verifies_through_the_host_verifier()
    {
        var manifest = Read("single-manifest.json");

        var result = PluginSignatureVerifier.VerifySingleFileDigest(
            Read("digest.txt"), manifest, Signature(manifest, single: true), null, [Key]);

        result.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void A_one_byte_change_outside_the_builds_of_the_manifest_is_refused()
    {
        var manifest = Read("manifest.json");
        var signature = Signature(manifest, single: false);
        var changed = manifest.Replace("\"retries\": 3", "\"retries\": 4");

        changed.Should().NotBe(manifest);
        PluginSignatureVerifier.VerifyBuildDigest(Read("digest.txt"), changed, Framework, signature, null, [Key])
            .Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_one_byte_change_in_the_build_digest_is_refused()
    {
        var manifest = Read("manifest.json");
        var digest = Read("digest.txt");
        var changed = digest[..^1] + (digest[^1] == '0' ? "1" : "0");

        PluginSignatureVerifier.VerifyBuildDigest(changed, manifest, Framework, Signature(manifest, single: false), null, [Key])
            .Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_one_byte_change_in_the_signature_is_refused()
    {
        var manifest = Read("manifest.json");
        var bytes = Convert.FromBase64String(Signature(manifest, single: false));
        bytes[7] ^= 1;

        PluginSignatureVerifier.VerifyBuildDigest(Read("digest.txt"), manifest, Framework, Convert.ToBase64String(bytes), null, [Key])
            .Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void The_single_file_vector_does_not_verify_as_a_build()
    {
        var manifest = Read("manifest.json");

        PluginSignatureVerifier.VerifySingleFileDigest(Read("digest.txt"), manifest, Signature(manifest, single: false), null, [Key])
            .Status.Should().Be(SignatureStatus.VerificationFailed);
    }
}
