using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Reeve.Infrastructure.Authentication;

public static class ChallengeBinding
{
    public static string Compute(string verifier)
        => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));

    public static bool Matches(string? verifier, string? expectedChallenge)
    {
        if (string.IsNullOrEmpty(verifier) || string.IsNullOrEmpty(expectedChallenge))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(Compute(verifier)),
            Encoding.UTF8.GetBytes(expectedChallenge));
    }
}
