using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManifestSignatureValidatorTests
{
    private static readonly string ValidSignatureBase64 = Convert.ToBase64String(new byte[64]);

    private static readonly string ValidPublicKeyBase64 = Convert.ToBase64String(new byte[32]);

    [Fact]
    public void test_manifest_with_valid_signature_passes_validation()
    {
        var errors = PluginManifestSignatureValidator.ValidateSignatureFields(ValidSignatureBase64, "test-author");

        errors.Should().BeEmpty();
    }

    [Fact]
    public void test_manifest_with_null_signature_passes_validation()
    {
        var errors = PluginManifestSignatureValidator.ValidateSignatureFields(null, null);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void test_manifest_with_malformed_signature_fails()
    {
        var errors = PluginManifestSignatureValidator.ValidateSignatureFields("not-valid-base64!!!", null);

        errors.Should().NotBeEmpty();
        errors.Should().Contain(e => e.Contains("base64"));
    }

    [Fact]
    public void test_manifest_with_wrong_length_signature_fails()
    {
        var tooShort = Convert.ToBase64String(new byte[16]);
        var errors = PluginManifestSignatureValidator.ValidateSignatureFields(tooShort, null);

        errors.Should().NotBeEmpty();
        errors.Should().Contain(e => e.Contains("88"));
    }

    [Fact]
    public void test_manifest_with_signature_containing_whitespace_fails()
    {
        var withWhitespace = "AAAA AAAA";
        var errors = PluginManifestSignatureValidator.ValidateSignatureFields(withWhitespace, null);

        errors.Should().NotBeEmpty();
    }

    [Fact]
    public void test_manifest_with_oversized_signedby_fails()
    {
        var tooLong = new string('x', 201);
        var errors = PluginManifestSignatureValidator.ValidateSignatureFields(ValidSignatureBase64, tooLong);

        errors.Should().NotBeEmpty();
        errors.Should().Contain(e => e.Contains("200"));
    }

    [Fact]
    public void test_validate_public_key_with_valid_key_returns_no_errors()
    {
        var errors = PluginManifestSignatureValidator.ValidatePublicKey(ValidPublicKeyBase64);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void test_validate_public_key_with_malformed_base64_fails()
    {
        var errors = PluginManifestSignatureValidator.ValidatePublicKey("not-base64!!!");

        errors.Should().NotBeEmpty();
    }

    [Fact]
    public void test_validate_public_key_with_wrong_length_fails()
    {
        var tooShort = Convert.ToBase64String(new byte[16]);
        var errors = PluginManifestSignatureValidator.ValidatePublicKey(tooShort);

        errors.Should().NotBeEmpty();
        errors.Should().Contain(e => e.Contains("44"));
    }

    [Fact]
    public void test_validate_public_key_31_byte_key_is_rejected()
    {
        var key31 = Convert.ToBase64String(new byte[31]);
        key31.Length.Should().Be(44);
        var errors = PluginManifestSignatureValidator.ValidatePublicKey(key31);

        errors.Should().NotBeEmpty("a 31-byte key is not a valid Ed25519 public key");
    }

    [Fact]
    public void test_validate_public_key_33_byte_key_is_rejected()
    {
        var key33 = Convert.ToBase64String(new byte[33]);
        key33.Length.Should().Be(44);
        var errors = PluginManifestSignatureValidator.ValidatePublicKey(key33);

        errors.Should().NotBeEmpty("a 33-byte key is not a valid Ed25519 public key");
    }

    [Fact]
    public void test_validate_public_key_with_bits_beyond_the_key_is_rejected()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var canonical = ValidPublicKeyBase64;
        var spelled = canonical[..^2] + alphabet[alphabet.IndexOf(canonical[^2]) | 1] + "=";
        spelled.Should().NotBe(canonical);

        var errors = PluginManifestSignatureValidator.ValidatePublicKey(spelled);

        errors.Should().ContainSingle();
    }

    [Fact]
    public void test_canonical_public_key_maps_a_spelling_with_whitespace_to_the_canonical_form_and_leaves_garbage_alone()
    {
        var canonical = ValidPublicKeyBase64;

        PluginManifestSignatureValidator.CanonicalPublicKey(canonical[..10] + "\n" + canonical[10..]).Should().Be(canonical);
        PluginManifestSignatureValidator.CanonicalPublicKey("not a key").Should().Be("not a key");
    }
}
