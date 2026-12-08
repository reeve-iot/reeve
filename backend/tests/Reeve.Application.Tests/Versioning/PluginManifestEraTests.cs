using AwesomeAssertions;
using Reeve.Application.Versioning;
using Xunit;

namespace Reeve.Application.Tests.Versioning;

public sealed class PluginManifestEraTests
{
    private static readonly string Retired = Convert.ToBase64String(new byte[64]);

    private static readonly string Current = Convert.ToBase64String(new byte[3309]);

    private static string Flat(string? signature, bool floor = true) =>
        "{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"dllAssetName\":\"p.dll\",\"sha256\":\"" + new string('a', 64) + "\""
        + (signature is null ? "" : $",\"signature\":\"{signature}\"")
        + (floor ? ",\"minSdkVersion\":\"1.0.0\"" : "") + "}";

    private static string List(params string?[] signatures) =>
        "{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\",\"dllAssetName\":\"p.dll\",\"builds\":["
        + string.Join(",", signatures.Select((signature, index) =>
            $"{{\"targetFramework\":\"net{10 + index}.0\",\"sha256\":\"{new string('c', 64)}\",\"minSdkVersion\":\"1.0.0\""
            + (signature is null ? "" : $",\"signature\":\"{signature}\"") + "}"))
        + "]}";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_manifest_carrying_a_64_byte_signature_is_signed_under_the_retired_algorithm(bool floor) =>
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(Flat(Retired, floor)).Should().BeTrue();

    [Fact]
    public void A_builds_list_with_a_64_byte_signature_on_any_build_is_signed_under_the_retired_algorithm()
    {
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(List(Retired, Retired)).Should().BeTrue();
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(List(Current, Retired)).Should().BeTrue();
    }

    [Fact]
    public void A_manifest_signed_with_ml_dsa_or_not_signed_at_all_is_not_taken_for_a_retired_one()
    {
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(Flat(Current)).Should().BeFalse();
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(Flat(null)).Should().BeFalse();
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(Flat(null, floor: false)).Should().BeFalse();
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(List(Current)).Should().BeFalse();
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(List((string?)null)).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"signature\":7}")]
    [InlineData("{\"signature\":\"sig\"}")]
    public void A_text_that_is_no_manifest_or_carries_no_readable_signature_is_not_a_retired_one(string? text) =>
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(text).Should().BeFalse();

    [Fact]
    public void The_classification_depends_on_the_text_alone_and_ignores_whitespace_around_the_signature() =>
        PluginManifestEra.IsSignedUnderRetiredAlgorithm(Flat(" " + Retired + " ")).Should().BeTrue();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_flat_pre_split_manifest_is_refused_with_the_named_reason_whatever_the_floor_policy_is(bool warnOnFloor)
    {
        var host = new HostRuntimeVersion(HostRuntimeVersion.Current.Major, null, warnOnFloor);

        var resolution = PluginEntryResolver.ResolveManifest(Flat(Retired, floor: false), host);

        resolution.Entry.Should().BeOfType<PluginEntry.Refused>().Which.Reason.Should().Be(PluginManifestEra.SignatureRetiredCode);
        ((PluginEntry.Refused)resolution.Entry).UpgradeHostCures.Should().BeFalse();
    }

    [Fact]
    public void A_builds_list_with_retired_signatures_is_refused_with_the_named_reason_not_as_an_invalid_manifest()
    {
        var resolution = PluginEntryResolver.ResolveManifest(List(Retired), HostRuntimeVersion.Current);

        resolution.Entry.Should().BeOfType<PluginEntry.Refused>().Which.Reason.Should().Be(PluginManifestEra.SignatureRetiredCode);
    }

    [Fact]
    public void A_wasm_manifest_with_a_retired_signature_is_refused_with_the_named_reason()
    {
        var wasm = "{\"pluginTypeId\":\"p\",\"loader\":\"wasm\",\"moduleAssetName\":\"p.wasm\",\"signature\":\"" + Retired + "\",\"minSdkVersion\":\"1.0.0\"}";

        PluginEntryResolver.JudgeWasm(wasm, HostRuntimeVersion.Current).Refusal!.Reason
            .Should().Be(PluginManifestEra.SignatureRetiredCode);
        PluginEntryResolver.ResolveManifest(wasm, HostRuntimeVersion.Current).Entry
            .Should().BeOfType<PluginEntry.Refused>().Which.Reason.Should().Be(PluginManifestEra.SignatureRetiredCode);
    }

    [Fact]
    public void A_floorless_manifest_without_a_retired_signature_keeps_the_floor_reason()
    {
        var resolution = PluginEntryResolver.ResolveManifest(Flat(null, floor: false), HostRuntimeVersion.Current);

        resolution.Entry.Should().BeOfType<PluginEntry.Refused>().Which.Reason.Should().Be("sdk_floor_missing");
    }

    [Fact]
    public void A_current_manifest_still_resolves()
    {
        var resolution = PluginEntryResolver.ResolveManifest(Flat(Current), HostRuntimeVersion.Current);

        resolution.Entry.Should().BeOfType<PluginEntry.Resolved>();
    }
}
