using Microsoft.AspNetCore.DataProtection.KeyManagement;

namespace Reeve.Infrastructure.Persistence;

public static class DataProtectionKeyRingReadability
{
    public static void Validate(IKeyManager keyManager, IReadOnlySet<Guid> expectedKeyIds)
    {
        var keys = keyManager.GetAllKeys().ToDictionary(key => key.KeyId);
        foreach (var keyId in expectedKeyIds)
        {
            if (!keys.ContainsKey(keyId))
                throw new InvalidOperationException($"Data Protection could not read key '{keyId}' from the configured key ring. Startup is stopping to prevent creation of a replacement key.");
        }
        foreach (var key in keys.Values.Where(key => !key.IsRevoked))
        {
            try
            {
                if (key.CreateEncryptor() is null) throw new InvalidOperationException("Data Protection returned no encryptor.");
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Data Protection could not decrypt key '{key.KeyId}' from the configured key ring. Startup is stopping to prevent creation of a replacement key.", exception);
            }
        }
    }
}
