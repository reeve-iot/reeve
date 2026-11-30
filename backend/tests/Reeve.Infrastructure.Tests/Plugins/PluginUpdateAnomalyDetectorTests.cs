using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginUpdateAnomalyDetectorTests
{
    private static PluginSnapshot Snap(
        string pluginTypeId = "acme-foo",
        string dllAssetName = "AcmeFoo.dll",
        string? signedBy = "acme",
        SignatureStatus status = SignatureStatus.Verified,
        string? verifyingKey = "KEY_A",
        IReadOnlyList<string>? capabilities = null,
        string version = "1.0.0",
        string sha256 = "deadbeef",
        PluginLoaderKind loader = PluginLoaderKind.Native) =>
        new(pluginTypeId, dllAssetName, signedBy, status, verifyingKey,
            capabilities ?? new[] { "lights" }, version, sha256, loader);

    private static PluginSnapshot SnapV(
        string version, string sha256,
        SignatureStatus status = SignatureStatus.Verified,
        string? verifyingKey = "KEY_A",
        PluginLoaderKind loader = PluginLoaderKind.Native) =>
        new("acme-foo", "AcmeFoo.dll", "acme", status, verifyingKey, new[] { "lights" }, version, sha256, loader);

    private static IReadOnlyList<string> Codes(IReadOnlyList<PluginUpdateAnomaly> a) =>
        a.Select(x => x.Code).OrderBy(c => c).ToList();

    [Fact]
    public void Reinstalling_an_unsigned_version_over_itself_asks_for_confirmation_as_its_first_install_did()
    {
        var unsigned = SnapV("1.0.0", "same", SignatureStatus.Unsigned, verifyingKey: null);

        var anomalies = PluginUpdateAnomalyDetector.Detect(previous: unsigned, candidate: unsigned);

        Codes(anomalies).Should().Equal(PluginAnomalyCodes.UnsignedInstall);
    }

    [Fact]
    public void Updating_one_unsigned_version_to_another_does_not_repeat_the_unsigned_confirmation()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            SnapV("1.0.0", "a", SignatureStatus.Unsigned, verifyingKey: null),
            SnapV("1.1.0", "b", SignatureStatus.Unsigned, verifyingKey: null));

        anomalies.Should().BeEmpty();
    }

    [Fact]
    public void No_previous_and_verified_candidate_yields_no_anomaly()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(previous: null, candidate: Snap());
        anomalies.Should().BeEmpty();
    }

    [Fact]
    public void No_previous_and_unsigned_candidate_yields_unsigned_install()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            previous: null, candidate: Snap(status: SignatureStatus.Unsigned, verifyingKey: null));
        Codes(anomalies).Should().ContainSingle().Which.Should().Be(PluginAnomalyCodes.UnsignedInstall);
    }

    [Fact]
    public void Same_snapshot_yields_no_anomaly()
    {
        PluginUpdateAnomalyDetector.Detect(Snap(), Snap()).Should().BeEmpty();
    }

    [Fact]
    public void Changed_verifying_key_yields_signing_key_changed_critical()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(verifyingKey: "KEY_A"), Snap(verifyingKey: "KEY_B"));
        anomalies.Should().ContainSingle(a => a.Code == PluginAnomalyCodes.SigningKeyChanged
            && a.Severity == PluginAnomalySeverity.Critical
            && a.Previous == "KEY_A" && a.Candidate == "KEY_B");
    }

    [Fact]
    public void Dropped_signature_yields_signature_dropped_critical()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(status: SignatureStatus.Verified),
            Snap(status: SignatureStatus.Unsigned, verifyingKey: null));
        Codes(anomalies).Should().Contain(PluginAnomalyCodes.SignatureDropped);
        anomalies.Single(a => a.Code == PluginAnomalyCodes.SignatureDropped)
            .Severity.Should().Be(PluginAnomalySeverity.Critical);
    }

    [Fact]
    public void Changed_plugin_type_id_yields_critical()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(pluginTypeId: "acme-foo"), Snap(pluginTypeId: "acme-bar"));
        anomalies.Should().ContainSingle(a => a.Code == PluginAnomalyCodes.PluginTypeIdChanged
            && a.Severity == PluginAnomalySeverity.Critical);
    }

    [Fact]
    public void Changed_dll_name_and_signed_by_are_warnings()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(dllAssetName: "Old.dll", signedBy: "acme"),
            Snap(dllAssetName: "New.dll", signedBy: "evil"));
        Codes(anomalies).Should().Contain(new[] { PluginAnomalyCodes.DllNameChanged, PluginAnomalyCodes.SignedByChanged });
        anomalies.Where(a => a.Code is PluginAnomalyCodes.DllNameChanged or PluginAnomalyCodes.SignedByChanged)
            .Should().NotBeEmpty().And.OnlyContain(a => a.Severity == PluginAnomalySeverity.Warning);
    }

    [Fact]
    public void Broadened_capabilities_is_a_warning()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(capabilities: new[] { "lights" }),
            Snap(capabilities: new[] { "lights", "locks" }));
        anomalies.Should().ContainSingle(a => a.Code == PluginAnomalyCodes.CapabilityBroadened
            && a.Severity == PluginAnomalySeverity.Warning);
    }

    [Fact]
    public void Narrowed_capabilities_is_not_an_anomaly()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(capabilities: new[] { "lights", "locks" }),
            Snap(capabilities: new[] { "lights" }));
        Codes(anomalies).Should().NotContain(PluginAnomalyCodes.CapabilityBroadened);
    }

    [Fact]
    public void Same_version_different_sha256_yields_code_changed_same_version_critical()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            SnapV("1.0.0", "aaaa"), SnapV("1.0.0", "bbbb"));
        anomalies.Should().ContainSingle(a => a.Code == PluginAnomalyCodes.CodeChangedSameVersion
            && a.Severity == PluginAnomalySeverity.Critical
            && a.Previous == "aaaa" && a.Candidate == "bbbb");
    }

    [Fact]
    public void Same_version_same_sha256_does_not_yield_code_changed()
    {
        PluginUpdateAnomalyDetector.Detect(SnapV("1.0.0", "aaaa"), SnapV("1.0.0", "aaaa"))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public void Different_version_different_sha256_does_not_yield_code_changed()
    {
        PluginUpdateAnomalyDetector.Detect(SnapV("1.0.0", "aaaa"), SnapV("2.0.0", "bbbb"))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public void CodeChangedSameVersion_anomaly_serialises_with_the_parking_json_shape()
    {
        var anomaly = PluginUpdateAnomalyDetector
            .Detect(SnapV("1.0.0", "aaaa"), SnapV("1.0.0", "bbbb"))
            .Single(a => a.Code == PluginAnomalyCodes.CodeChangedSameVersion);

        var json = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new { anomaly.Code, anomaly.Severity, anomaly.Previous, anomaly.Candidate },
        });
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var first = doc.RootElement[0];
        first.GetProperty("Code").GetString().Should().Be("code_changed_same_version");
        first.GetProperty("Severity").GetString().Should().Be("critical");
        first.GetProperty("Previous").GetString().Should().Be("aaaa");
        first.GetProperty("Candidate").GetString().Should().Be("bbbb");
    }

    [Fact]
    public void Native_same_version_different_sha256_still_yields_code_changed_same_version()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            SnapV("1.0.0", "aaaa", loader: PluginLoaderKind.Native),
            SnapV("1.0.0", "bbbb", loader: PluginLoaderKind.Native));
        anomalies.Select(a => a.Code).Should().Contain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public void Native_verified_to_unsigned_still_yields_signature_dropped()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(status: SignatureStatus.Verified, loader: PluginLoaderKind.Native),
            Snap(status: SignatureStatus.Unsigned, verifyingKey: null, loader: PluginLoaderKind.Native));
        anomalies.Select(a => a.Code).Should().Contain(PluginAnomalyCodes.SignatureDropped);
    }

    [Fact]
    public void Wasm_same_version_different_sha256_does_NOT_yield_code_changed_same_version()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            SnapV("1.0.0", "aaaa", loader: PluginLoaderKind.Wasm),
            SnapV("1.0.0", "bbbb", loader: PluginLoaderKind.Wasm));
        anomalies.Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public void Wasm_verified_to_unsigned_does_NOT_yield_signature_dropped()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(status: SignatureStatus.Verified, loader: PluginLoaderKind.Wasm),
            Snap(status: SignatureStatus.Unsigned, verifyingKey: null, loader: PluginLoaderKind.Wasm));
        anomalies.Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.SignatureDropped);
    }

    [Fact]
    public void Native_to_wasm_yields_loader_changed_critical()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(loader: PluginLoaderKind.Native),
            Snap(loader: PluginLoaderKind.Wasm));
        anomalies.Should().ContainSingle(a =>
            a.Code == PluginAnomalyCodes.LoaderChanged
            && a.Severity == PluginAnomalySeverity.Critical
            && a.Previous == nameof(PluginLoaderKind.Native)
            && a.Candidate == nameof(PluginLoaderKind.Wasm));
    }

    [Fact]
    public void Wasm_to_native_yields_loader_changed_critical()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(loader: PluginLoaderKind.Wasm),
            Snap(loader: PluginLoaderKind.Native));
        anomalies.Should().ContainSingle(a =>
            a.Code == PluginAnomalyCodes.LoaderChanged
            && a.Severity == PluginAnomalySeverity.Critical);
    }

    [Fact]
    public void Same_loader_native_does_NOT_yield_loader_changed()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(loader: PluginLoaderKind.Native),
            Snap(loader: PluginLoaderKind.Native));
        anomalies.Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.LoaderChanged);
    }

    [Fact]
    public void Same_loader_wasm_does_NOT_yield_loader_changed()
    {
        var anomalies = PluginUpdateAnomalyDetector.Detect(
            Snap(loader: PluginLoaderKind.Wasm),
            Snap(loader: PluginLoaderKind.Wasm));
        anomalies.Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.LoaderChanged);
    }
}
