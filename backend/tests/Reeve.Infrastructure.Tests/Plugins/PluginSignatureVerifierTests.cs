using System.Text;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSignatureVerifierTests : IDisposable
{
    private const string Manifest = "{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\"}";

    private readonly MlDsaTestKey _testKey = new();
    private readonly string _tempDllPath = Path.GetTempFileName();

    public void Dispose()
    {
        _testKey.Dispose();
        if (File.Exists(_tempDllPath))
            File.Delete(_tempDllPath);
    }

    private string SignDll(byte[] dllBytes)
    {
        File.WriteAllBytes(_tempDllPath, dllBytes);
        return _testKey.SignSingleFile(Manifest, _tempDllPath);
    }

    private SignatureVerificationResult Verify(string? signature, string? signedBy, params SigningKeyCandidate[] candidates) =>
        PluginSignatureVerifier.Verify(_tempDllPath, Manifest, signature, signedBy, candidates);

    [Fact]
    public void test_verify_with_valid_signature_returns_verified()
    {
        var sig = SignDll(Encoding.UTF8.GetBytes("dll-content-alpha"));

        var result = Verify(sig, null, _testKey.Candidate());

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

        var result = Verify(sig, null, _testKey.Candidate());

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be("signature_invalid");
    }

    [Fact]
    public void test_verify_with_missing_signature_returns_unsigned()
    {
        File.WriteAllBytes(_tempDllPath, Encoding.UTF8.GetBytes("some-dll"));

        var result = Verify(null, null, _testKey.Candidate());

        result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Reason.Should().Be("missing_signature");
    }

    [Fact]
    public void test_verify_with_missing_public_key_returns_unsigned()
    {
        var sig = SignDll(Encoding.UTF8.GetBytes("some-dll"));

        var result = Verify(sig, null);

        result.Status.Should().Be(SignatureStatus.Unsigned);
        result.Reason.Should().Be("key_not_configured");
    }

    [Fact]
    public void test_verify_with_signedby_mismatch_returns_key_mismatch()
    {
        var sig = SignDll(Encoding.UTF8.GetBytes("dll-content-gamma"));

        var result = Verify(sig, "author-A", _testKey.Candidate("author-B", pinned: true));

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be("key_mismatch");
    }

    [Fact]
    public void test_verify_with_malformed_signature_returns_failed_does_not_throw()
    {
        File.WriteAllBytes(_tempDllPath, Encoding.UTF8.GetBytes("some-dll"));

        var result1 = Verify("not-valid-base64!!!", null, _testKey.Candidate());
        result1.Status.Should().Be(SignatureStatus.VerificationFailed);

        var result2 = Verify(Convert.ToBase64String(new byte[16]), null, _testKey.Candidate());
        result2.Status.Should().Be(SignatureStatus.VerificationFailed);

        var result3 = Verify("", null, _testKey.Candidate());
        result3.Status.Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void fuzz_verify_with_random_inputs_never_throws()
    {
        var rng = new Random(42);
        File.WriteAllBytes(_tempDllPath, Encoding.UTF8.GetBytes("fuzz-dll-content"));
        var candidate = _testKey.Candidate();

        for (var i = 0; i < 100; i++)
        {
            var randomBytes = new byte[i % 2 == 0 ? 64 : 3309];
            rng.NextBytes(randomBytes);
            var randomSig = Convert.ToBase64String(randomBytes);

            var act = () => Verify(randomSig, null, candidate);
            act.Should().NotThrow($"iteration {i}: verifier must never throw on random input");
        }
    }

    [Fact]
    public void test_signedby_match_does_not_block_verification()
    {
        var sig = SignDll(Encoding.UTF8.GetBytes("dll-content-delta"));

        var result = Verify(sig, "same-author", _testKey.Candidate("same-author"));

        result.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void test_verify_with_wrong_public_key_returns_verification_failed()
    {
        var sig = SignDll(Encoding.UTF8.GetBytes("dll-content-epsilon"));
        using var differentKey = new MlDsaTestKey();

        var result = Verify(sig, null, differentKey.Candidate());

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be("signature_invalid");
    }

    [PerformanceFact]
    public void benchmark_verify_2mb_dll_under_50ms_average()
    {
        var dllBytes = new byte[2 * 1024 * 1024];
        new Random(12345).NextBytes(dllBytes);
        var sig = SignDll(dllBytes);
        var candidate = _testKey.Candidate();

        const int iterations = 100;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
        {
            Verify(sig, null, candidate);
        }
        sw.Stop();

        var avgMs = sw.Elapsed.TotalMilliseconds / iterations;
        avgMs.Should().BeLessThan(50.0,
            because: $"verifier must process a 2 MB DLL in under 50ms (avg was {avgMs:F2}ms)");
    }
}
