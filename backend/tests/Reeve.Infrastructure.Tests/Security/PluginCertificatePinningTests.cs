using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Reeve.Egress;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class PluginCertificatePinningTests
{
    private static X509Certificate2 SelfSigned(string cn = "test-bridge")
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static string Sha256Hex(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData));

    private static IReadOnlyDictionary<string, PluginTrustedCertificate> Pins(string host, params string[] thumbs)
        => new Dictionary<string, PluginTrustedCertificate> { [host] = new() { Sha256Thumbprints = thumbs } };

    [Fact]
    public void Unpinned_host_accepts_when_no_policy_errors()
    {
        using var cert = SelfSigned();
        PluginCertificatePinning.ShouldAccept("example.com", cert, SslPolicyErrors.None, pins: null)
            .Should().BeTrue();
    }

    [Fact]
    public void Unpinned_host_rejects_when_policy_errors()
    {
        using var cert = SelfSigned();
        PluginCertificatePinning.ShouldAccept("example.com", cert, SslPolicyErrors.RemoteCertificateChainErrors, pins: null)
            .Should().BeFalse("an un-pinned host must keep ordinary system validation");
    }

    [Fact]
    public void Pinned_host_accepts_matching_thumbprint_despite_chain_errors()
    {
        using var cert = SelfSigned();
        var pins = Pins("bridge.local", Sha256Hex(cert));

        PluginCertificatePinning.ShouldAccept("bridge.local", cert, SslPolicyErrors.RemoteCertificateChainErrors, pins)
            .Should().BeTrue("a pinned self-signed cert is trusted despite chain errors");
    }

    [Fact]
    public void Pinned_host_rejects_non_matching_thumbprint_even_without_errors()
    {
        using var cert = SelfSigned();
        using var other = SelfSigned("other-cert");
        var pins = Pins("bridge.local", Sha256Hex(other));

        PluginCertificatePinning.ShouldAccept("bridge.local", cert, SslPolicyErrors.None, pins)
            .Should().BeFalse("a pinned host is an exact allowlist — a different cert must be rejected");
    }

    [Fact]
    public void Pin_lookup_and_match_are_case_and_separator_insensitive()
    {
        using var cert = SelfSigned();
        var lower = Sha256Hex(cert).ToLowerInvariant();
        var withColons = string.Join(":", Enumerable.Range(0, lower.Length / 2).Select(i => lower.Substring(i * 2, 2)));
        var pins = Pins("BRIDGE.local", withColons);

        PluginCertificatePinning.ShouldAccept("bridge.LOCAL", cert, SslPolicyErrors.RemoteCertificateNameMismatch, pins)
            .Should().BeTrue("host lookup and thumbprint comparison ignore case and separators");
    }

    [Fact]
    public void Pinned_host_with_null_certificate_is_rejected()
    {
        var pins = Pins("bridge.local", "ABCD");

        PluginCertificatePinning.ShouldAccept("bridge.local", certificate: null, SslPolicyErrors.RemoteCertificateNotAvailable, pins)
            .Should().BeFalse();
    }
}
