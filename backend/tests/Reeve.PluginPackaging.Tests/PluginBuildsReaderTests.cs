using AwesomeAssertions;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.PluginPackaging.Tests;

public sealed class PluginBuildsReaderTests
{
    private const string Hash10 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Hash11 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static string Build(string framework, string hash, string? signature = null, string? floor = "7.5.0") =>
        "{\"targetFramework\":\"" + framework + "\",\"sha256\":\"" + hash + "\""
        + (signature is null ? "" : ",\"signature\":\"" + signature + "\"")
        + (floor is null ? "" : ",\"minBackendVersion\":\"" + floor + "\"") + "}";

    private static string List(string builds, string extraTopLevel = "") =>
        "{\"pluginTypeId\":\"p\",\"dllAssetName\":\"P.dll\"" + extraTopLevel + ",\"builds\":[" + builds + "]}";

    [Fact]
    public void A_list_reads_each_build_in_declared_order()
    {
        var reading = PluginBuildsReader.Read(List(
            Build("net10.0", Hash10, "sig10", "7.5.0") + "," + Build("net11.0", Hash11, "sig11", "8.0.0")));

        reading.InvalidDetail.Should().BeNull();
        reading.IsList.Should().BeTrue();
        reading.Builds.Select(b => b.TargetFramework).Should().Equal("net10.0", "net11.0");
        reading.Builds.Select(b => b.Sha256).Should().Equal(Hash10, Hash11);
        reading.Builds.Select(b => b.Signature).Should().Equal("sig10", "sig11");
        reading.Builds.Select(b => b.Compatibility.MinInclusive).Should().Equal(new SemVer(7, 5, 0), new SemVer(8, 0, 0));
        reading.Builds.Should().NotBeEmpty().And.OnlyContain(b => b.Compatibility.MaxExclusive == null, "a list manifest has no ceiling");
    }

    [Fact]
    public void A_sha256_with_the_oci_prefix_or_upper_case_reads_as_bare_lower_case_hex()
    {
        var reading = PluginBuildsReader.Read(List(Build("net10.0", "sha256:" + Hash10.ToUpperInvariant())));

        reading.Builds.Single().Sha256.Should().Be(Hash10);
    }

    [Theory]
    [InlineData("sha256", "\"sha256\":\"" + Hash10 + "\"")]
    [InlineData("signature", "\"signature\":\"c2ln\"")]
    [InlineData("minBackendVersion", "\"minBackendVersion\":\"1.0.0\"")]
    [InlineData("compatibility", "\"compatibility\":{\"minAppVersion\":\"1.0.0\"}")]
    [InlineData("Sha256 (case)", "\"Sha256\":\"" + Hash10 + "\"")]
    [InlineData("COMPATIBILITY (case)", "\"COMPATIBILITY\":{\"minAppVersion\":\"1.0.0\"}")]
    public void Builds_beside_a_top_level_build_field_is_invalid(string _, string field)
    {
        var reading = PluginBuildsReader.Read(List(Build("net10.0", Hash10), "," + field));

        reading.InvalidDetail.Should().NotBeNull();
    }

    [Fact]
    public void An_empty_list_is_invalid()
    {
        PluginBuildsReader.Read(List("")).InvalidDetail.Should().Contain("at least one");
    }

    [Fact]
    public void Builds_that_is_not_an_array_is_invalid()
    {
        PluginBuildsReader.Read("{\"dllAssetName\":\"P.dll\",\"builds\":{}}").InvalidDetail.Should().NotBeNull();
        PluginBuildsReader.Read("{\"dllAssetName\":\"P.dll\",\"builds\":null}").InvalidDetail.Should().NotBeNull();
    }

    [Theory]
    [InlineData("net10")]
    [InlineData("netstandard2.0")]
    [InlineData("net11.0-windows")]
    [InlineData("net10.0.1")]
    [InlineData("NET10.0")]
    [InlineData("net0.0")]
    [InlineData("net05.0")]
    [InlineData("net10.1")]
    [InlineData("")]
    [InlineData("../net10.0")]
    [InlineData("net1000.0")]
    [InlineData("net99999999999.0")]
    public void A_framework_that_is_not_netN_dot_0_is_invalid(string framework)
    {
        PluginBuildsReader.Read(List(Build(framework, Hash10))).InvalidDetail.Should().NotBeNull();
    }

    [Fact]
    public void A_build_without_a_framework_is_invalid()
    {
        PluginBuildsReader.Read(List("{\"sha256\":\"" + Hash10 + "\"}")).InvalidDetail.Should().Contain("targetFramework");
    }

    [Theory]
    [InlineData("net10.0")]
    [InlineData("net100.0")]
    public void Frameworks_are_compared_as_names_and_a_second_build_with_the_same_one_is_invalid(string framework)
    {
        PluginBuildsReader.Read(List(Build(framework, Hash10) + "," + Build(framework, Hash11)))
            .InvalidDetail.Should().Contain(framework);
    }

    [Fact]
    public void A_list_mixing_signed_and_unsigned_builds_is_invalid()
    {
        PluginBuildsReader.Read(List(Build("net10.0", Hash10, "sig") + "," + Build("net11.0", Hash11)))
            .InvalidDetail.Should().Contain("signed");
        PluginBuildsReader.Read(List(Build("net10.0", Hash10) + "," + Build("net11.0", Hash11, "sig")))
            .InvalidDetail.Should().Contain("signed");
    }

    [Fact]
    public void A_list_of_all_unsigned_builds_is_valid()
    {
        var reading = PluginBuildsReader.Read(List(Build("net10.0", Hash10) + "," + Build("net11.0", Hash11)));

        reading.InvalidDetail.Should().BeNull();
    }

    [Fact]
    public void Builds_on_a_wasm_manifest_is_invalid()
    {
        PluginBuildsReader.Read("{\"loader\":\"wasm\",\"moduleAssetName\":\"m.wasm\",\"builds\":[" + Build("net10.0", Hash10) + "]}")
            .InvalidDetail.Should().Contain("WebAssembly");
    }

    [Theory]
    [InlineData("{\"targetFramework\":\"net10.0\"}", "sha256")]
    [InlineData("{\"targetFramework\":\"net10.0\",\"sha256\":\"abc\"}", "sha256")]
    [InlineData("{\"targetFramework\":\"net10.0\",\"sha256\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAZ\"}", "sha256")]
    [InlineData("{\"targetFramework\":\"net10.0\",\"sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"minBackendVersion\":\"soon\"}", "minBackendVersion")]
    [InlineData("{\"targetFramework\":\"net10.0\",\"sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"signature\":5}", "signature")]
    [InlineData("{\"targetFramework\":\"net10.0\",\"sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"path\":\"../x\"}", "path")]
    [InlineData("\"net10.0\"", "object")]
    public void A_malformed_build_entry_is_invalid_and_names_the_field(string build, string field)
    {
        PluginBuildsReader.Read(List(build)).InvalidDetail.Should().Contain(field);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ nope")]
    [InlineData("[]")]
    public void Unreadable_input_reads_as_no_builds_and_no_complaint(string? json)
    {
        var reading = PluginBuildsReader.Read(json);

        reading.Builds.Should().BeEmpty();
        reading.InvalidDetail.Should().BeNull();
    }
}
