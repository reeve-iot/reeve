using System.Security.Cryptography;
using System.Text;

namespace Reeve.Mobile.Core.Services;

public static class OidcBindingChallenge
{
    public static string Compute(string bindingVerifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingVerifier);
        return Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(bindingVerifier)));
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }
}
