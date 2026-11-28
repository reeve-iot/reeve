using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class ObjectStorageEncryptor
{
    private const string KeyDerivationPurpose = "Reeve.ObjectStorage.Sensitive.v1.Key";

    private readonly IDataProtector _protector;

    public ObjectStorageEncryptor(IDataProtectionProvider dataProtectionProvider)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _protector = dataProtectionProvider.CreateProtector(KeyDerivationPurpose);
    }

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext) => _protector.Protect(plaintext.ToArray());

    public byte[] Decrypt(ReadOnlySpan<byte> blob) => _protector.Unprotect(blob.ToArray());
}
