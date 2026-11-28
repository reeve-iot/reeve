using System.Security.Cryptography;
using Reeve.Application.Authentication;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Authentication;

public sealed class RedisStepUpTokenStore(IConnectionMultiplexer multiplexer) : IStepUpTokenStore
{
    private readonly IConnectionMultiplexer multiplexer = multiplexer;

    public string Mint(Guid userId, StepUpPurpose purpose)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        multiplexer.GetDatabase().StringSet(
            Key(token), Payload(userId, purpose), StepUpTokenConstants.Expiry);
        return token;
    }

    public bool TryPeek(string token, Guid userId, StepUpPurpose purpose)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var stored = multiplexer.GetDatabase().StringGet(Key(token));
        return !stored.IsNullOrEmpty && stored.ToString() == Payload(userId, purpose);
    }

    public bool TryRedeem(string token, Guid userId, StepUpPurpose purpose)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var db = multiplexer.GetDatabase();

        var stored = db.StringGetDelete(Key(token));
        if (stored.IsNullOrEmpty)
        {
            return false;
        }

        return stored.ToString() == Payload(userId, purpose);
    }

    private static string Key(string token) => $"reeve:stepup:{token}";

    private static string Payload(Guid userId, StepUpPurpose purpose) => $"{userId:N}:{(int)purpose}";
}
