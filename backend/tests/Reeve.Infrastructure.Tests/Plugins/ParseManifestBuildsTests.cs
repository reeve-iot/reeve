using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ParseManifestBuildsTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Build(string framework) =>
        $$"""{"targetFramework":"{{framework}}","sha256":"{{Hash}}","minBackendVersion":"7.5.0"}""";

    private static string Manifest(string tail, string loader = "\"dllAssetName\": \"Acme.dll\"") => $$"""
    {
      "pluginTypeId": "acme.thing",
      "version": "1.0.0",
      "displayName": "Acme",
      {{loader}},
      "capabilities": ["output"],
      {{tail}}
    }
    """;

    private static Func<PluginRepositoryService.ManifestDocument> Parse(string tail, string loader = "\"dllAssetName\": \"Acme.dll\"") =>
        () => PluginRepositoryService.ParseManifest(Manifest(tail, loader));

    [Fact]
    public void A_list_manifest_parses_with_its_builds_and_no_top_level_hash_signature_or_floor()
    {
        var manifest = Parse($"\"builds\": [{Build("net10.0")},{Build("net11.0")}]")();

        manifest.Builds.Should().NotBeNull();
        manifest.Builds!.Select(b => b.TargetFramework).Should().Equal("net10.0", "net11.0");
        manifest.Sha256.Should().BeEmpty("a list has one hash per build, never one for the release");
        manifest.Signature.Should().BeNull();
        manifest.MinBackendVersion.Should().BeNull();
    }

    [Fact]
    public void A_flat_manifest_still_requires_its_top_level_sha256_and_declares_no_builds()
    {
        var flat = Parse($"\"sha256\": \"{Hash}\", \"minBackendVersion\": \"1.0.0\"")();
        flat.Builds.Should().BeNull();
        flat.Sha256.Should().Be(Hash);

        Parse("\"minBackendVersion\": \"1.0.0\"").Should().Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be("invalid_manifest");
    }

    [Theory]
    [InlineData("\"builds\": []")]
    [InlineData("\"builds\": {}")]
    [InlineData("\"builds\": [{\"targetFramework\":\"net10\",\"sha256\":\"" + Hash + "\"}]")]
    [InlineData("\"builds\": [{\"targetFramework\":\"net10.0\",\"sha256\":\"" + Hash + "\"},{\"targetFramework\":\"net10.0\",\"sha256\":\"" + Hash + "\"}]")]
    [InlineData("\"builds\": [{\"targetFramework\":\"net10.0\",\"sha256\":\"" + Hash + "\",\"signature\":\"c2ln\"},{\"targetFramework\":\"net11.0\",\"sha256\":\"" + Hash + "\"}]")]
    [InlineData("\"sha256\": \"" + Hash + "\", \"builds\": [{\"targetFramework\":\"net10.0\",\"sha256\":\"" + Hash + "\"}]")]
    [InlineData("\"minBackendVersion\": \"1.0.0\", \"builds\": [{\"targetFramework\":\"net10.0\",\"sha256\":\"" + Hash + "\"}]")]
    [InlineData("\"compatibility\": {\"minAppVersion\":\"1.0.0\"}, \"builds\": [{\"targetFramework\":\"net10.0\",\"sha256\":\"" + Hash + "\"}]")]
    public void An_invalid_builds_declaration_is_refused_as_invalid_build_with_its_detail(string tail)
    {
        var thrown = Parse(tail).Should().Throw<PluginInstallFailedException>().Which;

        thrown.Reason.Should().Be("invalid_build");
        thrown.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Builds_on_a_wasm_manifest_is_refused_as_invalid_build()
    {
        var wasm = "\"loader\": \"wasm\", \"moduleAssetName\": \"m.wasm\", \"abiVersion\": \"1.0\"";

        Parse($"\"sha256\": \"{Hash}\", \"builds\": [{Build("net10.0")}]", wasm).Should()
            .Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_build");
    }
}
