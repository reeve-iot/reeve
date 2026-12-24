using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginBuildVerifierTests : IDisposable
{
    private const string Entry = "Reeve.Plugins.Fixture.dll";
    private const string Matching = "matching";
    private sealed record PlannedBuild(int Major, string Json, MlDsaTestKey? Signer, bool WrongSignature);

    private readonly string _layer = Path.Combine(Path.GetTempPath(), "reeve-verifier-" + Guid.NewGuid().ToString("N"));
    private readonly MlDsaTestKey _key = new();

    public PluginBuildVerifierTests() => Directory.CreateDirectory(_layer);

    public void Dispose()
    {
        _key.Dispose();
        try { Directory.Delete(_layer, recursive: true); } catch (IOException) { }
    }

    private static SigningKeyCandidate Candidate(MlDsaTestKey key) => key.Candidate();

    private static byte[] Assembly(string name, string? targetFramework) => ManagedAssemblyBytes.Create(name, targetFramework);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private PlannedBuild WriteBuild(int major, MlDsaTestKey? signer, string? declaredHash = null, string? attribute = Matching, bool wrongSignature = false)
    {
        var bytes = Assembly("Fixture", attribute == Matching ? $".NETCoreApp,Version=v{major}.0" : attribute);
        var dir = Path.Combine(_layer, $"net{major}.0");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, Entry), bytes);
        var json = $"{{\"targetFramework\":\"net{major}.0\",\"sha256\":\"{declaredHash ?? Hash(bytes)}\",\"minSdkVersion\":\"1.4.0\"}}";
        return new PlannedBuild(major, json, signer, wrongSignature);
    }

    private string Manifest(params PlannedBuild[] builds)
    {
        var unsigned = $"{{\"pluginTypeId\":\"p\",\"dllAssetName\":\"{Entry}\",\"builds\":[{string.Join(",", builds.Select(b => b.Json))}]}}";
        var root = JsonNode.Parse(unsigned)!.AsObject();
        var array = root["builds"]!.AsArray();
        for (var i = 0; i < builds.Length; i++)
        {
            if (builds[i].Signer is not { } signer)
                continue;
            var framework = $"net{builds[i].Major}.0";
            array[i]!["signature"] = builds[i].WrongSignature
                ? signer.SignPayload(Encoding.UTF8.GetBytes("not the build"))
                : signer.SignBuild(unsigned, framework, Path.Combine(_layer, framework), Entry);
        }

        return root.ToJsonString();
    }

    private VerifiedBuilds Verify(string manifest, params MlDsaTestKey[] keys) =>
        PluginBuildVerifier.Verify(manifest, _layer, Entry, null, keys.Select(Candidate).ToList());

    private static Action Refusal(Func<object> act, string reason) =>
        () => act.Invoking(a => a()).Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be(reason);

    [Fact]
    public void A_two_build_layer_is_admitted_with_both_builds_verified_to_one_status_and_key()
    {
        var manifest = Manifest(WriteBuild(10, _key), WriteBuild(11, _key));

        var result = Verify(manifest, _key);

        result.IsList.Should().BeTrue();
        result.Builds.Select(b => b.Declaration.TargetFramework).Should().Equal("net10.0", "net11.0");
        result.Builds.Select(b => b.EntryPath).Should().Equal(
            Path.Combine(_layer, "net10.0", Entry), Path.Combine(_layer, "net11.0", Entry));
        result.Builds.Should().NotBeEmpty().And.OnlyContain(b => b.Signature.Status == SignatureStatus.Verified);
        result.Signature.Status.Should().Be(SignatureStatus.Verified);
        result.Signature.VerifyingPublicKeyMlDsa65.Should().Be(Candidate(_key).PublicKeyMlDsa65);
    }

    [Fact]
    public void An_unsigned_list_is_admitted_as_unsigned()
    {
        var result = Verify(Manifest(WriteBuild(10, null), WriteBuild(11, null)), _key);

        result.Signature.Status.Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_missing_build_directory_is_refused()
    {
        var manifest = Manifest(WriteBuild(10, _key), WriteBuild(11, _key));
        Directory.Delete(Path.Combine(_layer, "net11.0"), recursive: true);

        Refusal(() => Verify(manifest, _key), "invalid_build")();
    }

    [Fact]
    public void A_build_directory_without_the_entry_assembly_is_refused()
    {
        var manifest = Manifest(WriteBuild(10, _key));
        File.Delete(Path.Combine(_layer, "net10.0", Entry));

        Refusal(() => Verify(manifest, _key), "invalid_build")();
    }

    [Fact]
    public void An_entry_that_is_not_a_managed_assembly_is_refused()
    {
        var manifest = Manifest(WriteBuild(10, null));
        File.WriteAllText(Path.Combine(_layer, "net10.0", Entry), "not a PE image");

        Refusal(() => Verify(manifest), "invalid_build")();
    }

    [Theory]
    [InlineData(".NETCoreApp,Version=v11.0")]
    [InlineData(".NETCoreApp,Version=v9.0")]
    [InlineData(null)]
    [InlineData(".NETStandard,Version=v2.0")]
    public void An_entry_whose_framework_attribute_differs_from_the_declared_framework_is_refused(string? attribute)
    {
        var manifest = Manifest(WriteBuild(10, _key, attribute: attribute));

        var thrown = Verify_Throws(manifest, _key);

        thrown.Reason.Should().Be("invalid_build");
        thrown.Message.Should().Contain("net10.0");
    }

    private PluginInstallFailedException Verify_Throws(string manifest, params MlDsaTestKey[] keys)
    {
        var act = () => Verify(manifest, keys);
        return act.Should().Throw<PluginInstallFailedException>().Which;
    }

    [Fact]
    public void A_hash_that_does_not_match_the_entry_is_refused_even_when_the_signature_is_valid_for_the_entry()
    {
        var manifest = Manifest(WriteBuild(10, _key, declaredHash: new string('0', 64)));

        var thrown = Verify_Throws(manifest, _key);

        thrown.Reason.Should().Be("invalid_build");
        thrown.Message.Should().Contain("sha256");
    }

    [Fact]
    public void One_build_failing_verification_while_the_other_verifies_refuses_the_whole_release()
    {
        var manifest = Manifest(WriteBuild(10, _key), WriteBuild(11, _key, wrongSignature: true));

        Verify_Throws(manifest, _key).Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void Builds_verified_by_different_keys_refuse_the_whole_release()
    {
        using var other = new MlDsaTestKey();
        var manifest = Manifest(WriteBuild(10, _key), WriteBuild(11, other));

        Verify_Throws(manifest, _key, other).Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void Builds_that_fail_verification_alike_are_admitted_as_failed_so_the_status_is_recorded_not_hidden()
    {
        using var stranger = new MlDsaTestKey();
        var manifest = Manifest(WriteBuild(10, stranger), WriteBuild(11, stranger));

        Verify(manifest, _key).Signature.Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Theory]
    [InlineData("net10.0/reeve-plugin.json")]
    [InlineData("net10.0/deep/Reeve-Plugin.JSON")]
    public void A_manifest_below_the_top_of_the_layer_is_refused(string relative)
    {
        var manifest = Manifest(WriteBuild(10, _key));
        var path = Path.Combine(_layer, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");

        Verify_Throws(manifest, _key).Message.Should().Contain("reeve-plugin.json");
    }

    [Fact]
    public void A_manifest_at_the_top_of_the_layer_is_the_layers_own_and_is_not_refused()
    {
        var manifest = Manifest(WriteBuild(10, _key));
        File.WriteAllText(Path.Combine(_layer, "reeve-plugin.json"), manifest);

        Verify(manifest, _key).Builds.Should().ContainSingle();
    }

    [Fact]
    public void A_declared_framework_cannot_name_a_directory_outside_the_layer()
    {
        var manifest = $"{{\"dllAssetName\":\"{Entry}\",\"builds\":[{{\"targetFramework\":\"../net10.0\",\"sha256\":\"{new string('a', 64)}\"}}]}}";

        Verify_Throws(manifest).Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void A_flat_layer_that_is_its_entry_alone_verifies_as_a_single_file_and_its_hash_is_checked()
    {
        var bytes = Assembly("Flat", ".NETCoreApp,Version=v10.0");
        var entry = Path.Combine(_layer, Entry);
        File.WriteAllBytes(entry, bytes);
        string Flat(string hash, string signature) => $"{{\"dllAssetName\":\"{Entry}\",\"sha256\":\"{hash}\",\"signature\":\"{signature}\"}}";
        var unsigned = Flat(Hash(bytes), "");
        var signed = Flat(Hash(bytes), _key.SignSingleFile(unsigned, entry));

        var ok = Verify(signed, _key);

        ok.IsList.Should().BeFalse();
        ok.Builds.Single().EntryPath.Should().Be(entry);
        ok.Signature.Status.Should().Be(SignatureStatus.Verified);
        PluginBuildVerifier.Revalidate(signed, _layer, Entry, null, [_key.Candidate()]).Status.Should().Be(SignatureStatus.Verified);
        Verify_Throws(Flat(new string('0', 64), ""), _key).Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void A_flat_layer_with_more_than_its_entry_cannot_carry_a_verifiable_signature()
    {
        var bytes = Assembly("Flat", ".NETCoreApp,Version=v10.0");
        var entry = Path.Combine(_layer, Entry);
        File.WriteAllBytes(entry, bytes);
        File.WriteAllText(Path.Combine(_layer, "other.dll"), "x");
        var unsigned = $"{{\"dllAssetName\":\"{Entry}\",\"sha256\":\"{Hash(bytes)}\",\"signature\":\"\"}}";
        var signed = unsigned.Replace("\"signature\":\"\"", $"\"signature\":\"{_key.SignSingleFile(unsigned, entry)}\"");

        var ok = Verify(signed, _key);

        ok.Signature.Status.Should().Be(SignatureStatus.VerificationFailed);
        ok.Signature.Reason.Should().Be(PluginSignatureVerifier.FlatLayerNotSingleFile);
    }

    [Fact]
    public void A_flat_entry_that_is_not_a_managed_assembly_keeps_its_invalid_assembly_reason()
    {
        File.WriteAllText(Path.Combine(_layer, Entry), "text");

        Verify_Throws($"{{\"dllAssetName\":\"{Entry}\",\"sha256\":\"{new string('0', 64)}\"}}").Reason.Should().Be("invalid_assembly");
    }

    [Fact]
    public void A_flat_layer_may_carry_a_subdirectory_with_other_files_but_not_a_second_manifest()
    {
        var bytes = Assembly("Flat", ".NETCoreApp,Version=v10.0");
        File.WriteAllBytes(Path.Combine(_layer, Entry), bytes);
        Directory.CreateDirectory(Path.Combine(_layer, "runtimes", "linux"));
        File.WriteAllText(Path.Combine(_layer, "runtimes", "linux", "native.so"), "x");
        var json = $"{{\"dllAssetName\":\"{Entry}\",\"sha256\":\"{Hash(bytes)}\"}}";

        Verify(json).Builds.Should().ContainSingle();

        File.WriteAllText(Path.Combine(_layer, "runtimes", "reeve-plugin.json"), "{}");
        Verify_Throws(json).Message.Should().Contain("reeve-plugin.json");
    }

    [Fact]
    public void A_signed_dotnet_build_that_holds_the_file_the_pool_starts_programs_by_is_refused()
    {
        var build = WriteBuild(11, _key);
        File.WriteAllBytes(Path.Combine(_layer, "net11.0", NativePluginFile.FileName), NativePackage.PluginFile("p", "1.0.0", "program"));

        var refusal = Verify_Throws(Manifest(build), _key);

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain("net11.0").And.Contain(NativePluginFile.FileName);
    }

    [Fact]
    public void A_flat_dotnet_layer_that_holds_the_file_the_pool_starts_programs_by_is_refused()
    {
        var bytes = Assembly("Flat", ".NETCoreApp,Version=v11.0");
        File.WriteAllBytes(Path.Combine(_layer, Entry), bytes);
        File.WriteAllBytes(Path.Combine(_layer, NativePluginFile.FileName), NativePackage.PluginFile("p", "1.0.0", "program"));

        var refusal = Verify_Throws($"{{\"dllAssetName\":\"{Entry}\",\"sha256\":\"{Hash(bytes)}\"}}");

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain(NativePluginFile.FileName);
    }

    private SignatureVerificationResult Revalidate(string manifest, params MlDsaTestKey[] keys) =>
        PluginBuildVerifier.Revalidate(manifest, _layer, Entry, null, keys.Select(Candidate).ToList());

    [Fact]
    public void An_intact_signed_layer_revalidates_as_verified_by_its_key()
    {
        var manifest = Manifest(WriteBuild(10, _key), WriteBuild(11, _key));

        var result = Revalidate(manifest, _key);

        result.Status.Should().Be(SignatureStatus.Verified);
        result.VerifyingPublicKeyMlDsa65.Should().Be(Candidate(_key).PublicKeyMlDsa65);
    }

    [Fact]
    public void A_build_replaced_on_disk_after_install_revalidates_as_failed_not_verified()
    {
        var manifest = Manifest(WriteBuild(10, _key), WriteBuild(11, _key));
        File.WriteAllBytes(Path.Combine(_layer, "net11.0", Entry), Assembly("Tampered", ".NETCoreApp,Version=v11.0"));

        var result = Revalidate(manifest, _key);

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.VerifyingPublicKeyMlDsa65.Should().BeNull();
    }

    [Fact]
    public void A_layer_that_lost_a_build_cannot_be_judged_and_is_a_typed_refusal_so_the_row_is_left_alone()
    {
        var manifest = Manifest(WriteBuild(10, _key), WriteBuild(11, _key));
        File.Delete(Path.Combine(_layer, "net11.0", Entry));

        var act = () => Revalidate(manifest, _key);

        act.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void Builds_that_differ_in_a_way_that_is_not_a_failure_are_a_refusal_not_a_verdict()
    {
        var manifest = Manifest(WriteBuild(10, _key), WriteBuild(11, null));

        var act = () => Revalidate(manifest, _key);

        act.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void An_entry_that_cannot_be_read_is_a_typed_refusal_not_an_io_exception()
    {
        var manifest = Manifest(WriteBuild(10, _key));
        using var held = new FileStream(Path.Combine(_layer, "net10.0", Entry), FileMode.Open, FileAccess.Read, FileShare.None);

        var act = () => Verify(manifest, _key);

        act.Should().Throw<PluginInstallFailedException>("an unreadable layer is refused like any other that does not check out");
    }
    private PlannedBuild WriteDependencyBuild(int major, MlDsaTestKey? signer)
    {
        var bytes = Assembly("Fixture", $".NETCoreApp,Version=v{major}.0");
        var dir = Path.Combine(_layer, $"net{major}.0");
        Directory.CreateDirectory(Path.Combine(dir, "runtimes", "linux-arm64", "native"));
        File.WriteAllBytes(Path.Combine(dir, Entry), bytes);
        File.WriteAllText(Path.Combine(dir, "ThirdParty.Dependency.dll"), "third-party");
        File.WriteAllText(Path.Combine(dir, "Fixture.deps.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "runtimes", "linux-arm64", "native", "libnative.so"), "arm64");
        var json = $"{{\"targetFramework\":\"net{major}.0\",\"sha256\":\"{Hash(bytes)}\"}}";
        return new PlannedBuild(major, json, signer, false);
    }

    [Fact]
    public void A_build_signed_over_its_file_listing_verifies_with_its_dependencies_and_native_libraries()
    {
        var manifest = Manifest(WriteDependencyBuild(10, _key));

        var result = Verify(manifest, _key);

        result.Signature.Status.Should().Be(SignatureStatus.Verified);
        Revalidate(manifest, _key).Status.Should().Be(SignatureStatus.Verified);
    }

    [Theory]
    [InlineData("ThirdParty.Dependency.dll")]
    [InlineData("Fixture.deps.json")]
    [InlineData("runtimes/linux-arm64/native/libnative.so")]
    public void Replacing_any_file_of_a_signed_build_fails_verification_not_only_the_entry(string relative)
    {
        var manifest = Manifest(WriteDependencyBuild(10, _key));
        File.WriteAllText(Path.Combine(_layer, "net10.0", relative), "trojan");

        Verify(manifest, _key).Signature.Status.Should().Be(SignatureStatus.VerificationFailed);
        Revalidate(manifest, _key).Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void Adding_a_file_to_a_signed_build_fails_verification()
    {
        var manifest = Manifest(WriteDependencyBuild(10, _key));
        File.WriteAllText(Path.Combine(_layer, "net10.0", "Extra.dll"), "planted");

        Verify(manifest, _key).Signature.Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_signature_over_the_entry_alone_does_not_vouch_for_the_files_beside_it()
    {
        var planned = WriteDependencyBuild(10, null);
        var unsigned = Manifest(planned);
        var entrySignature = _key.SignSingleFile(unsigned, Path.Combine(_layer, "net10.0", Entry));
        var root = JsonNode.Parse(unsigned)!.AsObject();
        root["builds"]![0]!["signature"] = entrySignature;

        var result = Verify(root.ToJsonString(), _key).Signature;

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be(PluginSignatureVerifier.SignatureInvalid);
    }

    [Fact]
    public void A_build_that_is_only_its_entry_still_verifies()
    {
        var manifest = Manifest(WriteBuild(10, _key));

        Verify(manifest, _key).Signature.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void The_files_the_host_writes_at_the_top_of_the_layer_are_outside_the_listing()
    {
        var manifest = Manifest(WriteDependencyBuild(10, _key));
        File.WriteAllText(Path.Combine(_layer, "reeve-plugin.json"), manifest);
        File.WriteAllText(Path.Combine(_layer, ".artifact-sha256"), new string('a', 64));

        Verify(manifest, _key).Signature.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void A_build_holding_a_symbolic_link_cannot_be_hashed_and_fails_verification()
    {
        var manifest = Manifest(WriteDependencyBuild(10, _key));
        File.CreateSymbolicLink(Path.Combine(_layer, "net10.0", "Linked.dll"), "/etc/hostname");

        var result = Verify(manifest, _key).Signature;

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be(Reeve.Infrastructure.Plugins.PluginSignatureVerifier.BuildUnhashable);
    }
}
