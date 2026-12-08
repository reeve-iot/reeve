using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManifestSignatureValidatorTests
{
    private static readonly string ValidPublicKeyBase64 = Convert.ToBase64String(new byte[1952]);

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
        errors.Should().Contain(e => e.Contains("2604"));
    }

    [Fact]
    public void test_validate_public_key_1951_byte_key_is_rejected()
    {
        var key31 = Convert.ToBase64String(new byte[1951]);
        var errors = PluginManifestSignatureValidator.ValidatePublicKey(key31);

        errors.Should().NotBeEmpty("a 1951-byte key is not a valid ML-DSA-65 public key");
    }

    [Fact]
    public void test_validate_public_key_1953_byte_key_is_rejected()
    {
        var key33 = Convert.ToBase64String(new byte[1953]);
        var errors = PluginManifestSignatureValidator.ValidatePublicKey(key33);

        errors.Should().NotBeEmpty("a 1953-byte key is not a valid ML-DSA-65 public key");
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
