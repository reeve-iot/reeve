using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using NSec.Cryptography;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSignatureVerifierTests : IDisposable
{
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;

    private static readonly byte[] TestKeySeed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private readonly Key _testKey;
    private readonly string _testPublicKeyBase64;
    private readonly string _tempDllPath;

    private static readonly byte[] KnownDllBytes = Encoding.UTF8.GetBytes("fake-dll-content-for-testing");

    private static readonly string KnownDllHexHash;
    private static readonly string KnownSignatureBase64;

    static PluginSignatureVerifierTests()
    {
        var hashBytes = SHA256.HashData(KnownDllBytes);
        KnownDllHexHash = Convert.ToHexString(hashBytes).ToLowerInvariant();

        var seed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var key = Key.Import(Ed25519, seed, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
        });
        var payload = Encoding.UTF8.GetBytes(KnownDllHexHash);
        var sig = Ed25519.Sign(key, payload);
        KnownSignatureBase64 = Convert.ToBase64String(sig);
    }

    public PluginSignatureVerifierTests()
    {
        _testKey = Key.Import(Ed25519, TestKeySeed, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
        });
        var pubKeyBytes = _testKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        _testPublicKeyBase64 = Convert.ToBase64String(pubKeyBytes);

        _tempDllPath = Path.GetTempFileName();
    }

    public void Dispose()
    {
        _testKey.Dispose();
        if (File.Exists(_tempDllPath))
            File.Delete(_tempDllPath);
    }

    private string SignDll(byte[] dllBytes)
    {
        var hashBytes = SHA256.HashData(dllBytes);
        var hexHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        var payload = Encoding.UTF8.GetBytes(hexHash);
        var sig = Ed25519.Sign(_testKey, payload);
        return Convert.ToBase64String(sig);
    }

    [Fact]
    public void test_verify_with_valid_signature_returns_verified()
    {
        var dllBytes = Encoding.UTF8.GetBytes("dll-content-alpha");
        File.WriteAllBytes(_tempDllPath, dllBytes);
        var sig = SignDll(dllBytes);

        var result = PluginSignatureVerifier.Verify(_tempDllPath, sig, null, _testPublicKeyBase64, null);

        result.Status.Should().Be(SignatureStatus.Verified);
        result.Reason.Should().BeNull();
    }

    [Fact]
    public void test_verify_with_tampered_dll_returns_verification_failed()
    {
        var originalBytes = Encoding.UTF8.GetBytes("dll-content-beta");
        var sig = SignDll(originalBytes);

        var tamperedBytes = (byte[])originalBytes.Clone();
        tamperedBytes[0] ^= 0xFF;
        File.WriteAllBytes(_tempDllPath, tamperedBytes);

        var result = PluginSignatureVerifier.Verify(_tempDllPath, sig, null, _testPublicKeyBase64, null);

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be("signature_invalid");
    }

    [Fact]
    public void test_verify_with_missing_signature_returns_unsigned()
    {
        File.WriteAllBytes(_tempDllPath, Encoding.UTF8.GetBytes("some-dll"));

        var result = PluginSignatureVerifier.Verify(_tempDllPath, null, null, _testPublicKeyBase64, null);

        result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Reason.Should().Be("missing_signature");
    }

    [Fact]
    public void test_verify_with_missing_public_key_returns_unsigned()
    {
        File.WriteAllBytes(_tempDllPath, Encoding.UTF8.GetBytes("some-dll"));
        var sig = SignDll(Encoding.UTF8.GetBytes("some-dll"));

        var result = PluginSignatureVerifier.Verify(_tempDllPath, sig, null, null, null);

        result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Reason.Should().Be("key_not_configured");
    }

    [Fact]
    public void test_verify_with_signedby_mismatch_returns_key_mismatch()
    {
        var dllBytes = Encoding.UTF8.GetBytes("dll-content-gamma");
        File.WriteAllBytes(_tempDllPath, dllBytes);
        var sig = SignDll(dllBytes);

        var result = PluginSignatureVerifier.Verify(
            _tempDllPath, sig, "author-A", _testPublicKeyBase64, "author-B");

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be("key_mismatch");
    }

    [Fact]
    public void test_verify_with_malformed_signature_returns_failed_does_not_throw()
    {
        File.WriteAllBytes(_tempDllPath, Encoding.UTF8.GetBytes("some-dll"));

        var result1 = PluginSignatureVerifier.Verify(_tempDllPath, "not-valid-base64!!!", null, _testPublicKeyBase64, null);
        result1.Status.Should().Be(SignatureStatus.VerificationFailed);

        var result2 = PluginSignatureVerifier.Verify(_tempDllPath, Convert.ToBase64String(new byte[16]), null, _testPublicKeyBase64, null);
        result2.Status.Should().Be(SignatureStatus.VerificationFailed);

        var result3 = PluginSignatureVerifier.Verify(_tempDllPath, "", null, _testPublicKeyBase64, null);
        result3.Status.Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void test_fixed_vector_verifies_correctly()
    {
        File.WriteAllBytes(_tempDllPath, KnownDllBytes);

        var result = PluginSignatureVerifier.Verify(
            _tempDllPath,
            KnownSignatureBase64,
            null,
            _testPublicKeyBase64,
            null);

        result.Status.Should().Be(SignatureStatus.Verified,
            because: $"the fixed vector must always verify with seed key: hash={KnownDllHexHash}, sig={KnownSignatureBase64}");
    }

    [Fact]
    public void fuzz_verify_with_random_inputs_never_throws()
    {
        var rng = new Random(42);
        File.WriteAllBytes(_tempDllPath, Encoding.UTF8.GetBytes("fuzz-dll-content"));

        for (var i = 0; i < 1000; i++)
        {
            var randomBytes = new byte[64];
            rng.NextBytes(randomBytes);
            var randomSig = Convert.ToBase64String(randomBytes);

            var act = () => PluginSignatureVerifier.Verify(_tempDllPath, randomSig, null, _testPublicKeyBase64, null);
            act.Should().NotThrow($"iteration {i}: verifier must never throw on random input");
        }
    }

    [Fact]
    public void test_signedby_match_does_not_block_verification()
    {
        var dllBytes = Encoding.UTF8.GetBytes("dll-content-delta");
        File.WriteAllBytes(_tempDllPath, dllBytes);
        var sig = SignDll(dllBytes);

        var result = PluginSignatureVerifier.Verify(
            _tempDllPath, sig, "same-author", _testPublicKeyBase64, "same-author");

        result.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void test_verify_with_wrong_public_key_returns_verification_failed()
    {
        var dllBytes = Encoding.UTF8.GetBytes("dll-content-epsilon");
        File.WriteAllBytes(_tempDllPath, dllBytes);
        var sig = SignDll(dllBytes);

        using var differentKey = Key.Create(Ed25519, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
        });
        var differentPubKey = Convert.ToBase64String(differentKey.PublicKey.Export(KeyBlobFormat.RawPublicKey));

        var result = PluginSignatureVerifier.Verify(_tempDllPath, sig, null, differentPubKey, null);

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be("signature_invalid");
    }

    [PerformanceFact]
    public void benchmark_verify_2mb_dll_under_50ms_average()
    {
        var dllBytes = new byte[2 * 1024 * 1024];
        new Random(12345).NextBytes(dllBytes);
        var benchPath = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(benchPath, dllBytes);
            var sig = SignDll(dllBytes);

            const int iterations = 100;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                PluginSignatureVerifier.Verify(benchPath, sig, null, _testPublicKeyBase64, null);
            }
            sw.Stop();

            var avgMs = sw.Elapsed.TotalMilliseconds / iterations;
            avgMs.Should().BeLessThan(50.0,
                because: $"verifier must process a 2 MB DLL in under 50ms (avg was {avgMs:F2}ms)");
        }
        finally
        {
            if (File.Exists(benchPath))
                File.Delete(benchPath);
        }
    }
}
