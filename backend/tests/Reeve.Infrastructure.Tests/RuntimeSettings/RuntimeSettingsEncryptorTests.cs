using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.Tests.RuntimeSettings;

public sealed class RuntimeSettingsEncryptorTests
{
    private static RuntimeSettingsEncryptor CreateEncryptor(IDataProtectionProvider? provider = null)
        => new(provider ?? new EphemeralDataProtectionProvider());

    [Fact]
    public void Constructor_throws_when_provider_null()
    {
        var action = () => new RuntimeSettingsEncryptor(null!);
        action.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Round_trip_small_payload()
    {
        var encryptor = CreateEncryptor();
        var plaintext = Encoding.UTF8.GetBytes("runtime-settings-value");

        var blob = encryptor.Encrypt(plaintext);
        var decrypted = encryptor.Decrypt(blob);

        decrypted.Should().BeEquivalentTo(plaintext);
    }

    [Fact]
    public void Round_trip_empty_payload()
    {
        var encryptor = CreateEncryptor();

        var blob = encryptor.Encrypt(Array.Empty<byte>());
        var decrypted = encryptor.Decrypt(blob);

        decrypted.Should().BeEmpty();
    }

    [Fact]
    public void Encrypt_produces_unique_ciphertext_per_call()
    {
        var encryptor = CreateEncryptor();
        var plaintext = Encoding.UTF8.GetBytes("same input");

        var blob1 = encryptor.Encrypt(plaintext);
        var blob2 = encryptor.Encrypt(plaintext);

        blob1.Should().NotBeEquivalentTo(blob2,
            "the data-protection wrap uses a fresh IV per call.");
        encryptor.Decrypt(blob1).Should().BeEquivalentTo(plaintext);
        encryptor.Decrypt(blob2).Should().BeEquivalentTo(plaintext);
    }

    [Fact]
    public void Encrypted_blob_does_not_contain_plaintext()
    {
        var encryptor = CreateEncryptor();
        var plaintext = Encoding.UTF8.GetBytes("super-secret-runtime-setting-XYZ");

        var blob = encryptor.Encrypt(plaintext);

        ContainsSubsequence(blob, plaintext).Should().BeFalse(
            "the encrypted blob must never embed the raw plaintext bytes.");
    }

    [Fact]
    public void Decrypt_throws_on_tampered_ciphertext()
    {
        var encryptor = CreateEncryptor();
        var plaintext = Encoding.UTF8.GetBytes("authenticated payload");

        var blob = encryptor.Encrypt(plaintext);
        blob[^5] ^= 0x01;

        var action = () => encryptor.Decrypt(blob);
        action.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Decrypt_throws_on_truncated_blob()
    {
        var encryptor = CreateEncryptor();
        var action = () => encryptor.Decrypt(new byte[4]);
        action.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Two_encryptors_on_same_provider_interop()
    {
        var provider = new EphemeralDataProtectionProvider();
        var encryptorA = new RuntimeSettingsEncryptor(provider);
        var encryptorB = new RuntimeSettingsEncryptor(provider);

        var plaintext = Encoding.UTF8.GetBytes("cross-instance round trip");
        var blob = encryptorA.Encrypt(plaintext);

        encryptorB.Decrypt(blob).Should().BeEquivalentTo(plaintext,
            "an encryptor built from the shared provider must unwrap another's output — " +
            "this is the property that makes multi-replica deployments work.");

        var blobFromB = encryptorB.Encrypt(plaintext);
        encryptorA.Decrypt(blobFromB).Should().BeEquivalentTo(plaintext);
    }

    [Fact]
    public void Different_providers_produce_different_keys()
    {
        var encryptorA = CreateEncryptor();
        var encryptorB = CreateEncryptor();

        var plaintext = Encoding.UTF8.GetBytes("different keys");
        var blob = encryptorA.Encrypt(plaintext);

        var action = () => encryptorB.Decrypt(blob);
        action.Should().Throw<CryptographicException>(
            "different data-protection key rings cannot unwrap each other's payloads.");
    }

    [Fact]
    public void RuntimeSettings_encryptor_is_isolated_from_ObjectStorage_encryptor()
    {
        var provider = new EphemeralDataProtectionProvider();
        var runtimeEncryptor = new RuntimeSettingsEncryptor(provider);
        var objectStorageEncryptor = new Reeve.Infrastructure.ObjectStorage.ObjectStorageEncryptor(provider);

        var plaintext = Encoding.UTF8.GetBytes("cross-encryptor isolation test");

        var runtimeBlob = runtimeEncryptor.Encrypt(plaintext);
        var objectStorageBlob = objectStorageEncryptor.Encrypt(plaintext);

        var action1 = () => objectStorageEncryptor.Decrypt(runtimeBlob);
        action1.Should().Throw<CryptographicException>(
            "RuntimeSettingsEncryptor and ObjectStorageEncryptor use different purpose strings.");

        var action2 = () => runtimeEncryptor.Decrypt(objectStorageBlob);
        action2.Should().Throw<CryptographicException>(
            "ObjectStorageEncryptor and RuntimeSettingsEncryptor use different purpose strings.");
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0) return true;

        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match) return true;
        }

        return false;
    }
}
