using AwesomeAssertions;
using Reeve.Application.Versioning;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Application.Tests.Versioning;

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
    public void A_framework_too_large_to_be_a_number_is_refused_by_the_selection_rather_than_thrown_from_it()
    {
        var resolution = PluginEntryResolver.ResolveManifest(List(Build("net99999999999.0", Hash10)), HostRuntimeVersion.Current);

        resolution.Entry.Should().BeOfType<PluginEntry.Refused>().Which.Reason.Should().Be("invalid_manifest");
    }

    [Theory]
    [InlineData("\"compatibility\":{\"minAppVersion\":\"2.0.0\",\"maxAppVersion\":\"3.0.0\"}", "2.0.0", "3.0.0")]
    [InlineData("\"minBackendVersion\":\"2.0.0\"", "2.0.0", null)]
    [InlineData("\"compatibility\":{\"minAppVersion\":\"2.0.0\"},\"minBackendVersion\":\"9.0.0\"", "2.0.0", null)]
    public void A_flat_manifest_reads_as_a_list_of_one_with_the_hash_signature_floor_and_ceiling_the_release_facts_carry(
        string compatibility, string? min, string? max)
    {
        var json = "{\"dllAssetName\":\"P.dll\",\"sha256\":\"" + Hash10 + "\",\"signature\":\"sig\"," + compatibility + "}";

        var reading = PluginBuildsReader.Read(json);
        var facts = PluginEntryResolver.ReadRelease(json);

        reading.InvalidDetail.Should().BeNull();
        reading.IsList.Should().BeFalse();
        var only = reading.Builds.Should().ContainSingle().Subject;
        only.TargetFramework.Should().BeNull("a flat manifest's framework is known only from its entry assembly");
        only.Sha256.Should().Be(facts.Sha256);
        only.Signature.Should().Be(facts.Signature);
        only.Compatibility.Should().Be(facts.Compatibility);
        only.Compatibility.MinInclusive.Should().Be(SemVer.TryParse(min, out var lo) ? lo : null);
        only.Compatibility.MaxExclusive.Should().Be(SemVer.TryParse(max, out var hi) ? hi : null);
    }

    [Fact]
    public void The_release_facts_of_a_list_carry_the_lowest_floor_and_a_signature_marker_but_no_single_hash()
    {
        var facts = PluginEntryResolver.ReadRelease(List(
            Build("net10.0", Hash10, "sig10", "7.5.0") + "," + Build("net11.0", Hash11, "sig11", "8.0.0")));

        facts.Sha256.Should().BeNull();
        facts.Signature.Should().NotBeNullOrEmpty("a signed list reads as signed for the marketplace chip and the update prediction");
        facts.Signature.Should().NotBe("sig10").And.NotBe("sig11", "the marker is never a value a file could be verified against");
        facts.Compatibility.Should().Be(new CompatibilityRange(new SemVer(7, 5, 0), null));
    }

    [Fact]
    public void A_list_with_a_build_that_has_no_floor_is_unconstrained_for_the_floor_gates()
    {
        var facts = PluginEntryResolver.ReadRelease(List(
            Build("net10.0", Hash10, floor: null) + "," + Build("net11.0", Hash11, floor: "8.0.0")));

        facts.Compatibility.Should().Be(new CompatibilityRange(null, null));
    }

    [Fact]
    public void An_unsigned_list_reads_as_unsigned()
    {
        PluginEntryResolver.ReadRelease(List(Build("net10.0", Hash10))).Signature.Should().BeNull();
    }

    [Fact]
    public void An_invalid_list_has_unconstrained_release_facts_and_is_refused_as_an_entry()
    {
        var json = List(Build("net10.0", Hash10) + "," + Build("net10.0", Hash11));

        PluginEntryResolver.ReadRelease(json).Should().Be(new PluginReleaseFacts(null, null, new CompatibilityRange(null, null)));
        PluginEntryResolver.ResolveManifest(json, HostRuntimeVersion.Current).Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));
    }
}
