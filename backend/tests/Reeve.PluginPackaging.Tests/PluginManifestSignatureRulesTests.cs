using Xunit;
using AwesomeAssertions;

namespace Reeve.PluginPackaging.Tests;

public sealed class PluginManifestSignatureRulesTests
{
    private static readonly string ValidSignatureBase64 = Convert.ToBase64String(new byte[64]);

    [Fact]
    public void A_valid_signature_is_accepted()
    {
        var errors = PluginManifestSignatureRules.ValidateSignatureFields(ValidSignatureBase64, "test-author");

        errors.Should().BeEmpty();
    }

    [Fact]
    public void A_missing_signature_is_accepted()
    {
        var errors = PluginManifestSignatureRules.ValidateSignatureFields(null, null);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void A_signature_that_is_not_base64_is_refused()
    {
        var errors = PluginManifestSignatureRules.ValidateSignatureFields("not-valid-base64!!!", null);

        errors.Should().NotBeEmpty();
    }

    [Fact]
    public void A_signature_of_the_wrong_length_is_refused()
    {
        var tooShort = Convert.ToBase64String(new byte[16]);
        var errors = PluginManifestSignatureRules.ValidateSignatureFields(tooShort, null);

        errors.Should().NotBeEmpty();
    }

    [Fact]
    public void A_signature_containing_whitespace_is_refused()
    {
        var withWhitespace = "AAAA AAAA";
        var errors = PluginManifestSignatureRules.ValidateSignatureFields(withWhitespace, null);

        errors.Should().NotBeEmpty();
    }

    [Fact]
    public void An_oversized_signedBy_is_refused()
    {
        var tooLong = new string('x', 201);
        var errors = PluginManifestSignatureRules.ValidateSignatureFields(ValidSignatureBase64, tooLong);

        errors.Should().NotBeEmpty();
    }
}
