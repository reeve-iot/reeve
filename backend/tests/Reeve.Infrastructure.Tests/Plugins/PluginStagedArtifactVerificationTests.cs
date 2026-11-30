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

    private static PluginRepositoryService.ManifestDocument Parse(string json) => PluginRepositoryService.ParseManifest(json);

    private static string Flat(string hash) =>
        $"{{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"sha256\":\"{hash}\"}}";

    [Fact]
    public void A_flat_entry_is_admitted_when_it_hashes_to_the_manifest_and_refused_when_it_does_not()
    {
        var dll = Assembly();
        var path = Path.Combine(_staging, Entry);
        File.WriteAllBytes(path, dll);

        var admitted = PluginRepositoryService.VerifyStagedArtifact(Parse(Flat(Hex(dll))), Flat(Hex(dll)), _staging, path, []);
        var refused = () => PluginRepositoryService.VerifyStagedArtifact(
            Parse(Flat(new string('4', 64))), Flat(new string('4', 64)), _staging, path, []);

        admitted!.Builds.Should().ContainSingle();
        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void A_flat_entry_that_is_not_a_managed_assembly_is_refused_as_an_invalid_assembly()
    {
        var path = Path.Combine(_staging, Entry);
        File.WriteAllText(path, "not a PE image");

        var refused = () => PluginRepositoryService.VerifyStagedArtifact(Parse(Flat(new string('0', 64))), Flat(new string('0', 64)), _staging, path, []);

        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_assembly");
    }

    [Fact]
    public void A_wasm_module_is_admitted_only_when_it_is_one_and_carries_no_builds()
    {
        const string wasm = "{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"displayName\":\"P\",\"loader\":\"wasm\",\"moduleAssetName\":\"m.wasm\",\"abiVersion\":\"1.0.0\",\"sha256\":\"" +
            "0000000000000000000000000000000000000000000000000000000000000000\"}";
        var path = Path.Combine(_staging, "m.wasm");
        File.WriteAllBytes(path, [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00]);
        var manifest = Parse(wasm);

        PluginRepositoryService.VerifyStagedArtifact(manifest, wasm, _staging, path, []).Should().BeNull();

        File.WriteAllText(path, "text");
        var refused = () => PluginRepositoryService.VerifyStagedArtifact(manifest, wasm, _staging, path, []);
        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_module");
    }

    [Fact]
    public void The_anomaly_digest_is_the_normalized_layer_digest_for_a_list_and_the_entry_hash_for_a_flat_manifest()
    {
        var layerDigest = new string('b', 64);
        var list = Parse($"{{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"builds\":[{{\"targetFramework\":\"net10.0\",\"sha256\":\"{new string('c', 64)}\"}}]}}");
        var flat = Parse(Flat(new string('a', 64)));

        PluginRepositoryService.AnomalyDigest(list, "sha256:" + layerDigest.ToUpperInvariant()).Should().Be(layerDigest);
        PluginRepositoryService.AnomalyDigest(flat, layerDigest).Should().Be(new string('a', 64));
    }

    private const string Wasm = "{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"displayName\":\"P\",\"loader\":\"wasm\",\"moduleAssetName\":\"m.wasm\",\"abiVersion\":\"1.0.0\",\"sha256\":\"" +
        "0000000000000000000000000000000000000000000000000000000000000000\"}";

    [Fact]
    public void A_wasm_layer_carrying_a_manifest_below_its_top_is_refused_as_a_native_one_is()
    {
        var path = Path.Combine(_staging, "m.wasm");
        File.WriteAllBytes(path, [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00]);
        Directory.CreateDirectory(Path.Combine(_staging, "2.1.0"));
        File.WriteAllText(Path.Combine(_staging, "2.1.0", "reeve-plugin.json"), "{}");

        var refused = () => PluginRepositoryService.VerifyStagedArtifact(Parse(Wasm), Wasm, _staging, path, []);

        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
    }

    [Fact]
    public void A_wasm_layer_whose_only_manifest_is_at_its_top_is_admitted()
    {
        var path = Path.Combine(_staging, "m.wasm");
        File.WriteAllBytes(path, [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00]);
        File.WriteAllText(Path.Combine(_staging, "reeve-plugin.json"), "{}");

        PluginRepositoryService.VerifyStagedArtifact(Parse(Wasm), Wasm, _staging, path, []).Should().BeNull();
    }

    [Theory]
    [InlineData(PluginRepositoryProvider.GitHub)]
    [InlineData(PluginRepositoryProvider.GitLab)]
    public void A_release_channel_that_downloads_one_dll_refuses_a_list_manifest_wherever_it_is_read(PluginRepositoryProvider provider)
    {
        var list = Parse($"{{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"builds\":[{{\"targetFramework\":\"net10.0\",\"sha256\":\"{new string('c', 64)}\"}}]}}");

        var refused = () => PluginRepositoryService.RefuseBuildsOutsideOci(list, provider);

        refused.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
        PluginRepositoryService.RefuseBuildsOutsideOci(list, PluginRepositoryProvider.Oci);
        PluginRepositoryService.RefuseBuildsOutsideOci(Parse(Flat(new string('a', 64))), provider);
    }
}
