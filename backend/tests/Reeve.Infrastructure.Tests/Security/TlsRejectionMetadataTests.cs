using System.Net.Security;
using AwesomeAssertions;
using Reeve.Egress;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class TlsRejectionMetadataTests
{
    [Fact]
    public void A_rejection_is_recorded_as_one_json_object_with_camel_case_names_and_its_nulls()
    {
        var rejection = new TlsRejection(
            "CN=Some CA",
            SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch,
            ["PartialChain", "UntrustedRoot"],
            "CN=host.example.com",
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero),
            "AB12");

        rejection.MetadataJson().Should().Be(
            """{"policyErrors":"RemoteCertificateNameMismatch, RemoteCertificateChainErrors","chainStatus":["PartialChain","UntrustedRoot"],"subject":"CN=host.example.com","issuer":"CN=Some CA","notBefore":"2026-01-02T03:04:05+00:00","notAfter":"2027-01-02T03:04:05+00:00","thumbprintSha256":"AB12"}""");
    }

    [Fact]
    public void A_rejection_of_an_unreadable_certificate_records_its_missing_parts_as_nulls()
    {
        var rejection = new TlsRejection("unknown", SslPolicyErrors.RemoteCertificateNotAvailable, [], null, null, null, null);

        rejection.MetadataJson().Should().Be(
            """{"policyErrors":"RemoteCertificateNotAvailable","chainStatus":[],"subject":null,"issuer":"unknown","notBefore":null,"notAfter":null,"thumbprintSha256":null}""");
    }
}
