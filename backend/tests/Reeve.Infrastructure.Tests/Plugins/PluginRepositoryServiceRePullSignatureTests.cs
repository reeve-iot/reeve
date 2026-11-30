using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using NSec.Cryptography;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceRePullSignatureTests : IDisposable
{
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;
    private static readonly byte[] TestKeySeed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private readonly Key _key;
    private readonly string _publicKeyBase64;
    private readonly string _wasmPath;

    private static readonly byte[] WasmBytes = { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00 };

    public PluginRepositoryServiceRePullSignatureTests()
    {
        _key = Key.Import(Ed25519, TestKeySeed, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
        });
        _publicKeyBase64 = Convert.ToBase64String(_key.PublicKey.Export(KeyBlobFormat.RawPublicKey));
        _wasmPath = Path.Combine(Path.GetTempPath(), $"reeve-repull-{Guid.NewGuid():N}.wasm");
        File.WriteAllBytes(_wasmPath, WasmBytes);
    }

    public void Dispose()
    {
        _key.Dispose();
        if (File.Exists(_wasmPath))
            File.Delete(_wasmPath);
    }

    private string Sign(byte[] bytes)
    {
        var hex = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return Convert.ToBase64String(Ed25519.Sign(_key, Encoding.UTF8.GetBytes(hex)));
    }

    [Fact]
    public void Require_on_good_signature_keeps_the_artifact_and_does_not_throw()
    {
        var sig = Sign(WasmBytes);

        var act = () => PluginRepositoryService.VerifyRePulledSignatureOrThrow(
            _wasmPath, isWasm: true,
            manifestSignature: sig, manifestSignedBy: null,
            candidates: [new SigningKeyCandidate(_publicKeyBase64, null)],
            requireSignatureWasm: true);

        act.Should().NotThrow();
        File.Exists(_wasmPath).Should().BeTrue("a verified re-pulled artifact must be kept");
    }

    [Fact]
    public void Require_on_bad_signature_deletes_the_artifact_and_throws()
    {
        var sig = Sign(Encoding.UTF8.GetBytes("a-different-artifact"));

        var act = () => PluginRepositoryService.VerifyRePulledSignatureOrThrow(
            _wasmPath, isWasm: true,
            manifestSignature: sig, manifestSignedBy: null,
            candidates: [new SigningKeyCandidate(_publicKeyBase64, null)],
            requireSignatureWasm: true);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be("signature_required");
        File.Exists(_wasmPath).Should().BeFalse("a re-pull whose signature fails must leave NOTHING written");
    }

    [Fact]
    public void Require_on_missing_signature_deletes_the_artifact_and_throws()
    {
        var act = () => PluginRepositoryService.VerifyRePulledSignatureOrThrow(
            _wasmPath, isWasm: true,
            manifestSignature: null, manifestSignedBy: null,
            candidates: [new SigningKeyCandidate(_publicKeyBase64, null)],
            requireSignatureWasm: true);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be("signature_required");
        File.Exists(_wasmPath).Should().BeFalse("an unsigned re-pulled artifact must not be kept when signatures are required");
    }

    [Fact]
    public void Require_with_no_key_configured_throws_a_code_that_judges_nothing()
    {
        var act = () => PluginRepositoryService.VerifyRePulledSignatureOrThrow(
            _wasmPath, isWasm: true,
            manifestSignature: Sign(WasmBytes), manifestSignedBy: null,
            candidates: [],
            requireSignatureWasm: true);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be("signature_key_not_configured");
        File.Exists(_wasmPath).Should().BeFalse("fail closed: nothing verified it");
    }

    [Fact]
    public void Require_on_an_unreadable_artifact_throws_a_code_that_judges_nothing()
    {
        var missing = _wasmPath + ".absent";

        var act = () => PluginRepositoryService.VerifyRePulledSignatureOrThrow(
            missing, isWasm: true,
            manifestSignature: Sign(WasmBytes), manifestSignedBy: null,
            candidates: [new SigningKeyCandidate(_publicKeyBase64, null)],
            requireSignatureWasm: true);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be("signature_artifact_unreadable");
    }

    [Fact]
    public void Flag_off_keeps_the_artifact_even_with_a_bad_signature()
    {
        var sig = Sign(Encoding.UTF8.GetBytes("a-different-artifact"));

        var act = () => PluginRepositoryService.VerifyRePulledSignatureOrThrow(
            _wasmPath, isWasm: true,
            manifestSignature: sig, manifestSignedBy: null,
            candidates: [new SigningKeyCandidate(_publicKeyBase64, null)],
            requireSignatureWasm: false);

        act.Should().NotThrow();
        File.Exists(_wasmPath).Should().BeTrue("with the flag off the gate must not fire");
    }

    [Fact]
    public void Non_wasm_artifact_is_not_gated_here()
    {
        var act = () => PluginRepositoryService.VerifyRePulledSignatureOrThrow(
            _wasmPath, isWasm: false,
            manifestSignature: null, manifestSignedBy: null,
            candidates: [new SigningKeyCandidate(_publicKeyBase64, null)],
            requireSignatureWasm: true);

        act.Should().NotThrow();
        File.Exists(_wasmPath).Should().BeTrue();
    }
}
