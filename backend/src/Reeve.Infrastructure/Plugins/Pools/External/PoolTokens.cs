using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Reeve.Infrastructure.Plugins.Pools.External;

public sealed class GeneratedPoolToken(string raw, string hash)
{
    public string Raw { get; } = raw;

    public string Hash { get; } = hash;

    public override string ToString() => "a pool token";
}

public static class PoolTokens
{
    public const string Prefix = "rpt_";

    private const int RandomByteLength = 32;
    private const int BodyLength = 43;

    public static GeneratedPoolToken Generate()
    {
        Span<byte> buffer = stackalloc byte[RandomByteLength];
        RandomNumberGenerator.Fill(buffer);
        var raw = Prefix + WebEncoders.Base64UrlEncode(buffer);
        return new GeneratedPoolToken(raw, Hash(raw));
    }

    public static string Hash(string raw) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    public static string SharedWithDefault(string holder) =>
        $"{holder} has the token of {PluginPoolsOptions.SectionName}:Default:Token. "
        + "Every pool has a token of its own: give the default pool a token of its own.";

    public static bool Same(string first, string second) =>
        CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(Hash(first)),
            Convert.FromHexString(Hash(second)));

    public static bool TryParse(string? raw)
    {
        if (raw is null || !raw.StartsWith(Prefix, StringComparison.Ordinal) || raw.Length != Prefix.Length + BodyLength)
        {
            return false;
        }

        foreach (var character in raw.AsSpan(Prefix.Length))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
