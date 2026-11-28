using System.Collections.Concurrent;
using System.Security.Cryptography;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Tests.Shared.Fakes;

public sealed class InMemoryStepUpTokenStore(ISystemClock systemClock) : IStepUpTokenStore
{
    private readonly ISystemClock systemClock = systemClock;

    private const int SweepThreshold = 128;

    private readonly ConcurrentDictionary<string, Entry> tokens = new(StringComparer.Ordinal);

    private sealed record Entry(Guid UserId, StepUpPurpose Purpose, DateTimeOffset ExpiresAtUtc);

    public string Mint(Guid userId, StepUpPurpose purpose)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var now = systemClock.UtcNow;
        if (tokens.Count >= SweepThreshold)
        {
            SweepExpired(now);
        }

        tokens[Key(token)] = new Entry(userId, purpose, now + StepUpTokenConstants.Expiry);
        return token;
    }

    public bool TryPeek(string token, Guid userId, StepUpPurpose purpose)
    {
        if (string.IsNullOrWhiteSpace(token) || !tokens.TryGetValue(Key(token), out var entry))
        {
            return false;
        }

        return Matches(entry, userId, purpose, systemClock.UtcNow);
    }

    public bool TryRedeem(string token, Guid userId, StepUpPurpose purpose)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (!tokens.TryRemove(Key(token), out var entry))
        {
            return false;
        }

        return Matches(entry, userId, purpose, systemClock.UtcNow);
    }

    private static bool Matches(Entry entry, Guid userId, StepUpPurpose purpose, DateTimeOffset now) =>
        entry.ExpiresAtUtc > now && entry.UserId == userId && entry.Purpose == purpose;

    private void SweepExpired(DateTimeOffset now)
    {
        foreach (var pair in tokens)
        {
            if (pair.Value.ExpiresAtUtc <= now)
            {
                tokens.TryRemove(pair);
            }
        }
    }

    private static string Key(string token) => $"stepup:{token}";
}
