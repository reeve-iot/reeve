using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.Authentication;

public sealed class TotpSecretEncryptor
{
    private const string KeyDerivationPurpose = "Reeve.Totp.Secrets.v1.Key";

    private readonly IDataProtector _protector;

    public TotpSecretEncryptor(IDataProtectionProvider dataProtectionProvider)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _protector = dataProtectionProvider.CreateProtector(KeyDerivationPurpose);
    }

    public byte[] Encrypt(byte[] secretBytes)
    {
        ArgumentNullException.ThrowIfNull(secretBytes);
        return _protector.Protect(secretBytes);
    }

    public byte[] Decrypt(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        return _protector.Unprotect(blob);
    }
}
