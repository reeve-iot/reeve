using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Authentication;

internal static class SessionIdFingerprint
{
    public static string Of(string sessionId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..8];

    public static string OfKey(string sessionKey) => sessionKey[..8].ToUpperInvariant();
}
