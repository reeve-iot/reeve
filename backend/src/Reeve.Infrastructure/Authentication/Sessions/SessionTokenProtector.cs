using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.Authentication.Sessions;

public sealed class SessionTokenProtector(IDataProtectionProvider dataProtection)
{
    private readonly IDataProtector protector = dataProtection.CreateProtector("Reeve.Sessions.IdpRefreshToken.v1");

    public string Protect(string refreshToken) => protector.Protect(refreshToken);

    public string? Unprotect(string protectedToken)
    {
        try
        {
            return protector.Unprotect(protectedToken);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
