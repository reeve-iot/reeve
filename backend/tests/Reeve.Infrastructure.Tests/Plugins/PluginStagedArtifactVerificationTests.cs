using Reeve.Tests.Shared;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginStagedArtifactVerificationTests : IDisposable
{
    private const string Entry = "Reeve.Plugins.Fixture.dll";
    private readonly string _staging = Path.Combine(Path.GetTempPath(), "reeve-staged-" + Guid.NewGuid().ToString("N"));

    public PluginStagedArtifactVerificationTests() => Directory.CreateDirectory(_staging);

    public void Dispose()
    {
        try { Directory.Delete(_staging, recursive: true); } catch (IOException) { }
    }

    private static byte[] Assembly()
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName("Flat"), typeof(object).Assembly);
        builder.DefineDynamicModule("main");
        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static ManifestDocument Parse(string json) => PluginReleaseManifest.ParseManifest(json);

    private static string Flat(string hash) =>
        $"{{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"sha256\":\"{hash}\"}}";

    [Fact]
    public void A_flat_entry_is_admitted_when_it_hashes_to_the_manifest_and_refused_when_it_does_not()
    {
        var dll = Assembly();
        var path = Path.Combine(_staging, Entry);
        File.WriteAllBytes(path, dll);

        var admitted = PluginArtifactVerification.VerifyStagedArtifact(Parse(Flat(Hex(dll))), Flat(Hex(dll)), _staging, path, []);
        var refused = () => PluginArtifactVerification.VerifyStagedArtifact(
            Parse(Flat(new string('4', 64))), Flat(new string('4', 64)), _staging, path, []);

        admitted!.Builds.Should().ContainSingle();
        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void A_flat_entry_that_is_not_a_managed_assembly_is_refused_as_an_invalid_assembly()
    {
        var path = Path.Combine(_staging, Entry);
        File.WriteAllText(path, "not a PE image");

        var refused = () => PluginArtifactVerification.VerifyStagedArtifact(Parse(Flat(new string('0', 64))), Flat(new string('0', 64)), _staging, path, []);

        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_assembly");
    }

    [Fact]
    public void The_anomaly_digest_is_the_normalized_layer_digest_for_a_list_and_the_entry_hash_for_a_flat_manifest()
    {
        var layerDigest = new string('b', 64);
        var list = Parse($"{{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"builds\":[{{\"targetFramework\":\"net10.0\",\"sha256\":\"{new string('c', 64)}\"}}]}}");
        var flat = Parse(Flat(new string('a', 64)));

        PluginReleaseManifest.AnomalyDigest(list, "sha256:" + layerDigest.ToUpperInvariant()).Should().Be(layerDigest);
        PluginReleaseManifest.AnomalyDigest(flat, layerDigest).Should().Be(new string('a', 64));
    }

    [Fact]
    public void A_flat_layer_carrying_a_manifest_below_its_top_is_refused()
    {
        var dll = Assembly();
        var path = Path.Combine(_staging, Entry);
        File.WriteAllBytes(path, dll);
        Directory.CreateDirectory(Path.Combine(_staging, "2.1.0"));
        File.WriteAllText(Path.Combine(_staging, "2.1.0", "reeve-plugin.json"), "{}");

        var refused = () => PluginArtifactVerification.VerifyStagedArtifact(Parse(Flat(Hex(dll))), Flat(Hex(dll)), _staging, path, []);

        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void A_flat_layer_whose_only_manifest_is_at_its_top_is_admitted()
    {
        var dll = Assembly();
        var path = Path.Combine(_staging, Entry);
        File.WriteAllBytes(path, dll);
        File.WriteAllText(Path.Combine(_staging, "reeve-plugin.json"), "{}");

        PluginArtifactVerification.VerifyStagedArtifact(Parse(Flat(Hex(dll))), Flat(Hex(dll)), _staging, path, []).Should().NotBeNull();
    }

    [Theory]
    [InlineData(PluginRepositoryProvider.GitHub)]
    [InlineData(PluginRepositoryProvider.GitLab)]
    public void A_release_channel_that_downloads_one_dll_refuses_a_list_manifest_wherever_it_is_read(PluginRepositoryProvider provider)
    {
        var list = Parse($"{{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"builds\":[{{\"targetFramework\":\"net10.0\",\"sha256\":\"{new string('c', 64)}\"}}]}}");

        var refused = () => PluginReleaseManifest.RefuseBuildsOutsideOci(list, provider);

        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
        PluginReleaseManifest.RefuseBuildsOutsideOci(list, PluginRepositoryProvider.Oci);
        PluginReleaseManifest.RefuseBuildsOutsideOci(Parse(Flat(new string('a', 64))), provider);
    }

    [Theory]
    [InlineData(PluginRepositoryProvider.GitHub)]
    [InlineData(PluginRepositoryProvider.GitLab)]
    public void A_release_channel_that_downloads_one_file_refuses_an_executable_and_names_the_channel_that_carries_it(PluginRepositoryProvider provider)
    {
        var manifest = Parse(new NativePackage().Built().Manifest());

        var refused = () => PluginReleaseManifest.RefuseBuildsOutsideOci(manifest, provider);

        refused.Should().Throw<PluginInstallFailedException>().Which.Message.Should().Contain("executable").And.Contain("OCI registry");
        PluginReleaseManifest.RefuseBuildsOutsideOci(manifest, PluginRepositoryProvider.Oci);
    }
}
