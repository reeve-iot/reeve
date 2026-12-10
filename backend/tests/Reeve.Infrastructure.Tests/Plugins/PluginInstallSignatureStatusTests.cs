using System.Text;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallSignatureStatusTests : IDisposable
{
    private const string Manifest = "{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\"}";

    private readonly MlDsaTestKey _key = new();
    private readonly string _publicKeyBase64;
    private readonly string _buildDir;
    private readonly string _dllPath;
    private static readonly byte[] DllBytes = Encoding.UTF8.GetBytes("pretend-this-is-a-managed-assembly");

    public PluginInstallSignatureStatusTests()
    {
        _publicKeyBase64 = _key.PublicKeyBase64;
        _buildDir = Path.Combine(Path.GetTempPath(), $"reeve-install-sig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_buildDir);
        _dllPath = Path.Combine(_buildDir, "Reeve.Plugins.Fixture.dll");
        File.WriteAllBytes(_dllPath, DllBytes);
    }

    public void Dispose()
    {
        _key.Dispose();
        try { Directory.Delete(_buildDir, recursive: true); } catch (IOException) { }
    }

    private string Sign(byte[] bytes)
    {
        var path = Path.Combine(_buildDir, $"signed-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, bytes);
        return _key.SignSingleFile(Manifest, path);
    }

    private (SignatureVerificationResult Result, bool Blocks) Resolve(
        string? signature,
        string? publicKey,
        bool requireSignature = false) =>
        PluginArtifactVerification.ResolveInstallSignature(
            _dllPath,
            isWasm: true,
            manifestJson: Manifest,
            manifestSignature: signature,
            manifestSignedBy: null,
            candidates: publicKey is null ? [] : [new SigningKeyCandidate(publicKey, null)],
            requireSignature: false,
            requireSignatureWasm: requireSignature);

    [Fact]
    public void A_valid_signature_is_recorded_as_Verified()
    {
        var result = Resolve(Sign(DllBytes), _publicKeyBase64);

        result.Result.Status.Should().Be(SignatureStatus.Verified);
        result.Result.Reason.Should().BeNull();
    }

    [Fact]
    public void A_tampered_artifact_is_recorded_as_VerificationFailed()
    {
        var result = Resolve(Sign(Encoding.UTF8.GetBytes("other")), _publicKeyBase64);

        result.Result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Result.Reason.Should().Be("signature_invalid");
    }

    [Fact]
    public void A_release_without_a_repository_key_is_Unsigned_with_a_diagnosable_reason()
    {
        var result = Resolve(Sign(DllBytes), publicKey: null);

        result.Result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Result.Reason.Should().Be("key_not_configured");
    }

    [Fact]
    public void A_release_with_no_signature_at_all_is_Unsigned()
    {
        var result = Resolve(signature: null, publicKey: _publicKeyBase64);

        result.Result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Result.Reason.Should().Be("missing_signature");
    }

    public enum ReleaseSignature { None, Valid, Tampered }

    [Theory]
    [InlineData(true, ReleaseSignature.None, true)]
    [InlineData(true, ReleaseSignature.Tampered, true)]
    [InlineData(true, ReleaseSignature.Valid, false)]
    [InlineData(false, ReleaseSignature.None, false)]
    [InlineData(false, ReleaseSignature.Tampered, false)]
    public void Only_a_verified_release_passes_when_signatures_are_required(
        bool requireSignature, ReleaseSignature signature, bool blocks)
    {
        var manifestSignature = signature switch
        {
            ReleaseSignature.Valid => Sign(DllBytes),
            ReleaseSignature.Tampered => Sign(Encoding.UTF8.GetBytes("other")),
            _ => null,
        };

        Resolve(manifestSignature, _publicKeyBase64, requireSignature).Blocks.Should().Be(blocks);
    }

    private static (SignatureVerificationResult Result, bool Blocks) ResolveNative(
        string dllPath, string? signature, string? publicKey, bool requireSignature = true) =>
        PluginArtifactVerification.ResolveInstallSignature(
            dllPath, isWasm: false, manifestJson: Manifest,
            manifestSignature: signature, manifestSignedBy: null,
            candidates: publicKey is null ? [] : [new SigningKeyCandidate(publicKey, null)],
            requireSignature: requireSignature, requireSignatureWasm: false);

    private string StageSingleFileNative(params string[] otherFiles)
    {
        var directory = Path.Combine(_buildDir, $"native-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var dll = Path.Combine(directory, "Reeve.Plugins.Fixture.dll");
        File.WriteAllBytes(dll, DllBytes);
        foreach (var other in otherFiles)
            File.WriteAllText(Path.Combine(directory, other), "other");
        return dll;
    }

    [Fact]
    public void A_native_release_that_is_its_entry_alone_is_verified_as_a_single_file_and_passes_when_signatures_are_required()
    {
        var dll = StageSingleFileNative();

        var native = ResolveNative(dll, _key.SignSingleFile(Manifest, dll), _publicKeyBase64);

        native.Result.Status.Should().Be(SignatureStatus.Verified);
        native.Result.VerifyingPublicKeyMlDsa65.Should().Be(_publicKeyBase64);
        native.Blocks.Should().BeFalse();
    }

    [Fact]
    public void A_native_single_file_release_signed_for_other_bytes_is_refused_when_signatures_are_required()
    {
        var dll = StageSingleFileNative();

        var native = ResolveNative(dll, Sign(Encoding.UTF8.GetBytes("other")), _publicKeyBase64);

        native.Result.Status.Should().Be(SignatureStatus.VerificationFailed);
        native.Result.Reason.Should().Be(PluginSignatureVerifier.SignatureInvalid);
        native.Blocks.Should().BeTrue();
    }

    [Fact]
    public void A_native_single_file_release_signed_as_a_build_does_not_verify()
    {
        var dll = StageSingleFileNative();
        var asBuild = _key.SignPayload(PluginBuildDigest.Payload(
            PluginBuildDigest.Compute(Path.GetDirectoryName(dll)!, Path.GetFileName(dll)).Digest,
            PluginManifestDigest.Compute(Manifest)));

        ResolveNative(dll, asBuild, _publicKeyBase64).Result.Status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_flat_native_layer_with_more_than_its_entry_is_refused_even_with_a_signature_over_the_entry()
    {
        var dll = StageSingleFileNative("extra.dll");

        var native = ResolveNative(dll, _key.SignSingleFile(Manifest, dll), _publicKeyBase64);

        native.Result.Status.Should().Be(SignatureStatus.VerificationFailed);
        native.Result.Reason.Should().Be(PluginSignatureVerifier.FlatLayerNotSingleFile);
        native.Blocks.Should().BeTrue();
    }

    [Fact]
    public void The_wasm_lane_is_gated_by_its_own_flag_not_the_native_one()
    {
        var badSignature = Sign(Encoding.UTF8.GetBytes("other"));

        var nativeFlagOnly = PluginArtifactVerification.ResolveInstallSignature(
            _dllPath, isWasm: true, manifestJson: Manifest,
            manifestSignature: badSignature, manifestSignedBy: null,
            candidates: [new SigningKeyCandidate(_publicKeyBase64, null)],
            requireSignature: true, requireSignatureWasm: false);

        var wasmFlag = PluginArtifactVerification.ResolveInstallSignature(
            _dllPath, isWasm: true, manifestJson: Manifest,
            manifestSignature: badSignature, manifestSignedBy: null,
            candidates: [new SigningKeyCandidate(_publicKeyBase64, null)],
            requireSignature: false, requireSignatureWasm: true);

        nativeFlagOnly.Blocks.Should().BeFalse("RequireSignature is the native lane's flag");
        wasmFlag.Blocks.Should().BeTrue("RequireSignatureWasm is the wasm lane's flag");
    }

    [Fact]
    public void Parking_prediction_expects_Verified_for_a_signed_release_on_a_keyed_repository()
    {
        PluginArtifactVerification.PredictSignatureStatus(Sign(DllBytes), hasCandidateKey: true)
            .Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void Parking_prediction_expects_VerificationFailed_for_a_signature_of_the_retired_algorithm()
    {
        PluginArtifactVerification.PredictSignatureStatus(Convert.ToBase64String(new byte[64]), hasCandidateKey: true)
            .Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void Parking_prediction_expects_Unsigned_without_a_signature_or_without_a_key()
    {
        PluginArtifactVerification.PredictSignatureStatus(null, hasCandidateKey: true)
            .Should().Be(SignatureStatus.Unsigned);
        PluginArtifactVerification.PredictSignatureStatus(Sign(DllBytes), hasCandidateKey: false)
            .Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_signed_update_after_a_verified_install_raises_no_signature_anomaly()
    {
        var previous = new PluginSnapshot(
            "matter", "Reeve.Plugins.Matter.dll", "reeve", SignatureStatus.Verified, _publicKeyBase64,
            new[] { "storage" }, "2.11.8", "aaaa");

        var candidateStatus = Resolve(Sign(DllBytes), _publicKeyBase64).Result.Status;
        var candidate = new PluginSnapshot(
            "matter", "Reeve.Plugins.Matter.dll", "reeve", candidateStatus,
            candidateStatus == SignatureStatus.Verified ? _publicKeyBase64 : null,
            new[] { "storage" }, "2.12.0", "bbbb");

        var anomalies = PluginUpdateAnomalyDetector.Detect(previous, candidate);

        anomalies.Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.SignatureDropped);
    }

    [Fact]
    public void An_unsigned_update_after_a_verified_install_still_raises_signature_dropped()
    {
        var previous = new PluginSnapshot(
            "matter", "Reeve.Plugins.Matter.dll", "reeve", SignatureStatus.Verified, _publicKeyBase64,
            new[] { "storage" }, "2.11.8", "aaaa");

        var candidateStatus = Resolve(signature: null, publicKey: _publicKeyBase64)
            .Result.Status;
        var candidate = new PluginSnapshot(
            "matter", "Reeve.Plugins.Matter.dll", null, candidateStatus, null,
            new[] { "storage" }, "2.12.0", "bbbb");

        var anomalies = PluginUpdateAnomalyDetector.Detect(previous, candidate);

        anomalies.Select(a => a.Code).Should().Contain(PluginAnomalyCodes.SignatureDropped);
    }
}
