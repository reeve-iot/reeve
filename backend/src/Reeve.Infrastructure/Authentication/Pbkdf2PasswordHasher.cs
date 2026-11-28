using System.Security.Cryptography;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Authentication;

public sealed class Pbkdf2PasswordHasher : IPasswordHasher
{
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private const int IterationCount = 600_000;

    private readonly int hashIterations;

    public Pbkdf2PasswordHasher()
        : this(IterationCount)
    {
    }

    internal Pbkdf2PasswordHasher(int iterationCount)
    {
        hashIterations = iterationCount;
    }

    public string HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        Span<byte> salt = stackalloc byte[SaltSize];
        RandomNumberGenerator.Fill(salt);
        var derivedKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, hashIterations, HashAlgorithmName.SHA256, KeySize);

        return string.Join('.', "v1", hashIterations.ToString(), Convert.ToBase64String(salt), Convert.ToBase64String(derivedKey));
    }

    public bool VerifyPassword(string password, string passwordHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);

        var segments = passwordHash.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length != 4 || !string.Equals(segments[0], "v1", StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(segments[1], out var iterationCount))
        {
            return false;
        }

        var salt = Convert.FromBase64String(segments[2]);
        var expected = Convert.FromBase64String(segments[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterationCount, HashAlgorithmName.SHA256, KeySize);

        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
