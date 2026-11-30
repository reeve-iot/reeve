using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Mqtt;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttConnectionCaValidationTests : IDisposable
{
    private readonly X509Certificate2 _ca = CreateCa("CN=Broker CA");
    private readonly X509Certificate2 _otherCa = CreateCa("CN=Other CA");

    [Fact]
    public void A_broker_certificate_the_configured_ca_issued_for_the_broker_name_is_accepted()
    {
        using var broker = Issue(_ca, "broker.home.test");

        MqttConnection.ValidatesAgainstCa(broker, null, SslPolicyErrors.RemoteCertificateChainErrors, _ca).Should().BeTrue();
        MqttConnection.ValidatesAgainstCa(broker, null, SslPolicyErrors.None, _ca).Should().BeTrue();
    }

    [Theory]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch)]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors)]
    [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable)]
    public void A_broker_certificate_the_configured_ca_issued_is_refused_when_the_handshake_reports_more_than_a_chain_error(SslPolicyErrors errors)
    {
        using var otherService = Issue(_ca, "nas.home.test");

        MqttConnection.ValidatesAgainstCa(otherService, null, errors, _ca).Should().BeFalse();
    }

    [Fact]
    public void A_broker_certificate_another_ca_issued_is_refused()
    {
        using var broker = Issue(_otherCa, "broker.home.test");

        MqttConnection.ValidatesAgainstCa(broker, null, SslPolicyErrors.RemoteCertificateChainErrors, _ca).Should().BeFalse();
    }

    [Fact]
    public void No_broker_certificate_is_refused()
    {
        MqttConnection.ValidatesAgainstCa(null, null, SslPolicyErrors.RemoteCertificateNotAvailable, _ca).Should().BeFalse();
    }

    public void Dispose()
    {
        _ca.Dispose();
        _otherCa.Dispose();
    }

    private static X509Certificate2 CreateCa(string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
    }

    private static X509Certificate2 Issue(X509Certificate2 ca, string dnsName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        request.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        return request.Create(ca, now.AddDays(-1), now.AddDays(7), RandomNumberGenerator.GetBytes(8));
    }
}
