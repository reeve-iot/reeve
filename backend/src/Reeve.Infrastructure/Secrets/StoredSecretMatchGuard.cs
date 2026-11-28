using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Secrets;

public enum StoredSecretMatchOutcome
{
    Match,
    Mismatch,
    NotStoredValue,
    AlreadyReference,
    ConcurrentChange,
}

public static class StoredSecretMatchGuard
{
    public static StoredSecretMatchOutcome Evaluate(string? storedValue, string? resolvedValue)
    {
        if (storedValue is null)
            return StoredSecretMatchOutcome.NotStoredValue;
        if (storedValue.StartsWith("ref:", StringComparison.Ordinal))
            return StoredSecretMatchOutcome.AlreadyReference;
        var storedBytes = Encoding.UTF8.GetBytes(storedValue);
        var resolvedBytes = Encoding.UTF8.GetBytes(resolvedValue ?? string.Empty);
        try
        {
            return resolvedValue is not null && CryptographicOperations.FixedTimeEquals(storedBytes, resolvedBytes)
                ? StoredSecretMatchOutcome.Match
                : StoredSecretMatchOutcome.Mismatch;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(storedBytes);
            CryptographicOperations.ZeroMemory(resolvedBytes);
        }
    }
}
