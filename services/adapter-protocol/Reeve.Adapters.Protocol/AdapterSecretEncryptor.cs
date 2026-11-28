using System.Security.Cryptography;
using System.Text;
using Geralt;

namespace Reeve.Adapters.Protocol;

public class AdapterSecretEncryptor : IAdapterSecretEncryptor
{
    private readonly byte[] _privateKey = new byte[X25519.PrivateKeySize];
    private readonly byte[] _publicKey = new byte[X25519.PublicKeySize];
    private readonly bool _hasPrivateKey;

    public string PublicKeyHex { get; }

    public AdapterSecretEncryptor()
    {
        X25519.GenerateKeyPair(_publicKey, _privateKey);
        PublicKeyHex = ToHex(_publicKey);
        _hasPrivateKey = true;
    }

    public AdapterSecretEncryptor(string publicKeyHex)
    {
        var pk = FromHex(publicKeyHex);
        if (pk.Length != X25519.PublicKeySize)
            throw new ArgumentException($"Invalid public key size. Expected {X25519.PublicKeySize} bytes.");

        Array.Copy(pk, _publicKey, X25519.PublicKeySize);
        PublicKeyHex = publicKeyHex;
        _hasPrivateKey = false;
    }

    public string Encrypt(string plaintext, string recipientPublicKeyHex)
    {
        var recipientPublicKey = FromHex(recipientPublicKeyHex);
        if (recipientPublicKey.Length != X25519.PublicKeySize)
            throw new ArgumentException($"Invalid recipient public key size. Expected {X25519.PublicKeySize} bytes.");

        var ephemeralPrivateKey = new byte[X25519.PrivateKeySize];
        var ephemeralPublicKey = new byte[X25519.PublicKeySize];
        X25519.GenerateKeyPair(ephemeralPublicKey, ephemeralPrivateKey);

        var sharedKey = new byte[X25519.SharedKeySize];
        X25519.DeriveSenderSharedKey(sharedKey, ephemeralPrivateKey, recipientPublicKey);

        var nonce = new byte[Geralt.ChaCha20Poly1305.NonceSize];
        SecureRandom.Fill(nonce);

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plaintextBytes.Length + Geralt.ChaCha20Poly1305.TagSize];
        Geralt.ChaCha20Poly1305.Encrypt(ciphertext, plaintextBytes, nonce, sharedKey);

        var result = new byte[X25519.PublicKeySize + Geralt.ChaCha20Poly1305.NonceSize + ciphertext.Length];
        Buffer.BlockCopy(ephemeralPublicKey, 0, result, 0, X25519.PublicKeySize);
        Buffer.BlockCopy(nonce, 0, result, X25519.PublicKeySize, Geralt.ChaCha20Poly1305.NonceSize);
        Buffer.BlockCopy(ciphertext, 0, result, X25519.PublicKeySize + Geralt.ChaCha20Poly1305.NonceSize, ciphertext.Length);

        CryptographicOperations.ZeroMemory(ephemeralPrivateKey);
        CryptographicOperations.ZeroMemory(sharedKey);

        return ToHex(result);
    }

    public string Decrypt(string ciphertextWithMetadataHex)
    {
        if (!_hasPrivateKey)
            throw new InvalidOperationException("Private key not available for decryption.");

        var data = FromHex(ciphertextWithMetadataHex);
        if (data.Length < X25519.PublicKeySize + Geralt.ChaCha20Poly1305.NonceSize + Geralt.ChaCha20Poly1305.TagSize)
            throw new ArgumentException("Invalid ciphertext length.");

        var ephemeralPublicKey = data[..X25519.PublicKeySize];
        var nonce = data[X25519.PublicKeySize..(X25519.PublicKeySize + Geralt.ChaCha20Poly1305.NonceSize)];
        var ciphertext = data[(X25519.PublicKeySize + Geralt.ChaCha20Poly1305.NonceSize)..];

        var sharedKey = new byte[X25519.SharedKeySize];
        X25519.DeriveRecipientSharedKey(sharedKey, _privateKey, ephemeralPublicKey);

        var plaintextBytes = new byte[ciphertext.Length - Geralt.ChaCha20Poly1305.TagSize];
        try
        {
            Geralt.ChaCha20Poly1305.Decrypt(plaintextBytes, ciphertext, nonce, sharedKey);
            return Encoding.UTF8.GetString(plaintextBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedKey);
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    private static string ToHex(ReadOnlySpan<byte> data)
    {
        Span<char> hex = stackalloc char[Encodings.GetToHexBufferSize(data)];
        Encodings.ToHex(hex, data);
        return new string(hex);
    }

    private static byte[] FromHex(string hex)
    {
        var data = new byte[Encodings.GetFromHexBufferSize(hex)];
        Encodings.FromHex(data, hex);
        return data;
    }
}
