using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.RuntimeSettings;

public sealed class RuntimeSettingsEncryptor
{
    private const string KeyDerivationPurpose = "Reeve.RuntimeSettings.Sensitive.v1";

    private readonly IDataProtector _protector;

    public RuntimeSettingsEncryptor(IDataProtectionProvider dataProtectionProvider)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _protector = dataProtectionProvider.CreateProtector(KeyDerivationPurpose);
    }

    public byte[] Encrypt(byte[] plaintext) => _protector.Protect(plaintext);

    public byte[] Decrypt(byte[] blob) => _protector.Unprotect(blob);
}
