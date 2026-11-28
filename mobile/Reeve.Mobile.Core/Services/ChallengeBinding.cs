using System.Security.Cryptography;

namespace Reeve.Mobile.Core.Services;

public sealed class ChallengeBinding
{
    private const int VerifierByteLength = 32;

    private string? verifier;

    public string? Verifier => Volatile.Read(ref verifier);

    public string Mint()
    {
        var minted = Base64UrlEncode(RandomNumberGenerator.GetBytes(VerifierByteLength));
        Volatile.Write(ref verifier, minted);
        return minted;
    }

    public void Clear() => Volatile.Write(ref verifier, null);

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
