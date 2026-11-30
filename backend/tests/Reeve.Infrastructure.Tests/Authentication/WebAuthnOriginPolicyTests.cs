using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Authentication;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class WebAuthnOriginPolicyTests
{
    private const string ValidHash = "SsmtGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu_Pk";
    private const string ValidAndroidOrigin = "android:apk-key-hash:" + ValidHash;

    [Fact]
    public void Normalize_trims_entries_and_drops_blank_ones()
    {
        var result = WebAuthnOriginPolicy.Normalize(
            ["  https://reeve.example.com  ", "", "   ", ValidAndroidOrigin]);

        result.Should().Equal("https://reeve.example.com", ValidAndroidOrigin);
    }

    [Fact]
    public void Normalize_of_null_is_empty()
    {
        WebAuthnOriginPolicy.Normalize(null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("android:apk-key-hash:" + ValidHash, true)]
    [InlineData("android:anything-at-all", true)]
    [InlineData("https://reeve.example.com", false)]
    [InlineData("http://localhost:5173", false)]
    public void IsAndroidOrigin_keys_off_the_scheme_only(string origin, bool expected)
    {
        WebAuthnOriginPolicy.IsAndroidOrigin(origin).Should().Be(expected);
    }

    [Fact]
    public void A_correctly_encoded_android_origin_is_well_formed()
    {
        WebAuthnOriginPolicy.IsWellFormedAndroidOrigin(ValidAndroidOrigin).Should().BeTrue();
    }

    [Theory]
    [InlineData("android:apk-key-hash:4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9")]
    [InlineData("android:apk-key-hash:SsmtGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu/Pk")]
    [InlineData("android:apk-key-hash:SsmtGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu_Pk=")]
    [InlineData("android:apk-key-hash:SsmtGSgeuOmQ")]
    [InlineData("android:apk-key-hash:" + ValidHash + ValidHash)]
    [InlineData("android:apk-key-hash-sha256:" + ValidHash)]
    [InlineData("apk-key-hash:" + ValidHash)]
    public void A_mis_encoded_android_origin_is_not_well_formed(string origin)
    {
        WebAuthnOriginPolicy.IsWellFormedAndroidOrigin(origin).Should().BeFalse();
    }

    [Fact]
    public void FindMalformedAndroidOrigins_reports_only_the_broken_android_entries()
    {
        var malformed = WebAuthnOriginPolicy.FindMalformedAndroidOrigins(
        [
            "https://reeve.example.com",
            ValidAndroidOrigin,
            "android:apk-key-hash:nope",
            "",
        ]);

        malformed.Should().Equal("android:apk-key-hash:nope");
    }

    [Theory]
    [InlineData("4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9")]
    [InlineData("4a:c9:ad:19:28:1e:b8:e9:90:2d:9c:90:30:d6:92:91:6e:fa:8f:47:72:89:f0:72:60:8f:5a:6f:77:ae:fc:f9")]
    [InlineData("4A:c9:AD:19:28:1e:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:f9")]
    public void A_bare_certificate_fingerprint_is_recognised_as_one(string value)
    {
        WebAuthnOriginPolicy.IsCertificateFingerprint(value).Should().BeTrue();
    }

    [Theory]
    [InlineData("https://reeve.example.com")]
    [InlineData("http://localhost:5173")]
    [InlineData(ValidAndroidOrigin)]
    [InlineData("android:apk-key-hash:4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9")]
    [InlineData("4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47")]
    [InlineData("4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9:F9")]
    [InlineData("ZZ:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9")]
    [InlineData("4AC9AD19281EB8E9902D9C9030D692916EFA8F477289F072608F5A6F77AEFCF9")]
    [InlineData("")]
    public void An_origin_is_never_mistaken_for_a_fingerprint(string value)
    {
        WebAuthnOriginPolicy.IsCertificateFingerprint(value).Should().BeFalse();
    }

    [Fact]
    public void FindBareCertificateFingerprints_reports_only_the_scheme_less_hex()
    {
        const string bare = "4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9";

        var configured = new[]
        {
            "https://reeve.example.com",
            ValidAndroidOrigin,
            "  " + bare + "  ",
            "android:apk-key-hash:" + bare,
            "",
        };

        WebAuthnOriginPolicy.FindBareCertificateFingerprints(configured)
            .Should().ContainSingle(
                "the entry is trimmed like every other, and the PREFIXED paste on the next line belongs to the other finder")
            .Which.Should().Be(bare);

        WebAuthnOriginPolicy.FindMalformedAndroidOrigins(configured)
            .Should().ContainSingle()
            .Which.Should().Be("android:apk-key-hash:" + bare);
    }

    [Fact]
    public void FindBareCertificateFingerprints_tolerates_a_missing_list()
    {
        WebAuthnOriginPolicy.FindBareCertificateFingerprints(null).Should().BeEmpty();
        WebAuthnOriginPolicy.FindBareCertificateFingerprints([]).Should().BeEmpty();
    }

    [Fact]
    public void The_conversion_path_stays_uppercase_strict_even_though_the_detector_is_not()
    {
        const string lowercase = "4a:c9:ad:19:28:1e:b8:e9:90:2d:9c:90:30:d6:92:91:6e:fa:8f:47:72:89:f0:72:60:8f:5a:6f:77:ae:fc:f9";

        WebAuthnOriginPolicy.IsCertificateFingerprint(lowercase).Should().BeTrue();

        FluentActions.Invoking(() => WebAuthnOriginPolicy.AndroidOriginFromCertificateFingerprint(lowercase))
            .Should().Throw<ArgumentException>("the conversion has exactly one canonical input spelling");
    }

    [Fact]
    public void TryReadOrigin_extracts_the_origin_from_a_client_data_json_blob()
    {
        var clientData = Encoding.UTF8.GetBytes(
            $$"""{"type":"webauthn.get","challenge":"AAAA","origin":"{{ValidAndroidOrigin}}","androidPackageName":"dev.reeve_iot.mobile"}""");

        WebAuthnOriginPolicy.TryReadOrigin(clientData).Should().Be(ValidAndroidOrigin);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("{\"type\":\"webauthn.get\"}")]
    [InlineData("{\"origin\":42}")]
    public void TryReadOrigin_returns_null_rather_than_throwing_on_a_blob_it_cannot_read(string payload)
    {
        WebAuthnOriginPolicy.TryReadOrigin(Encoding.UTF8.GetBytes(payload)).Should().BeNull();
    }

    [Fact]
    public void TryReadOrigin_of_an_absent_blob_is_null()
    {
        WebAuthnOriginPolicy.TryReadOrigin(null).Should().BeNull();
        WebAuthnOriginPolicy.TryReadOrigin([]).Should().BeNull();
    }
}
