namespace Reeve.Adapters.Protocol;

public interface IAdapterSecretEncryptor
{
    string PublicKeyHex { get; }
    string Encrypt(string plaintext, string recipientPublicKeyHex);
    string Decrypt(string ciphertextWithMetadataHex);
}
