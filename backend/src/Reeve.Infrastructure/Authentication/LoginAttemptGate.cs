using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;

namespace Reeve.Infrastructure.Authentication;

public sealed class LoginAttemptGate(
    IRateLimitStorage storage,
    IOptions<RateLimitingStorageOptions> storageOptions,
    IOptions<LoginLockoutOptions> lockoutOptions,
    ILogger<LoginAttemptGate> logger)
{
    public const string Policy = "login-failures";
    public const string TotpPolicy = "totp-failures";

    private readonly IRateLimitStorage storage = storage;
    private readonly string keyPrefix = storageOptions.Value.KeyPrefix;
    private readonly LoginLockoutOptions options = lockoutOptions.Value;

    public async Task<LoginAttempt> BeginAsync(IPAddress? clientAddress, CancellationToken cancellationToken = default)
    {
        var address = ClientAddressKey.From(clientAddress);
        var attempt = await AcquireAsync(Policy, address, cancellationToken);
        if (attempt.Blocked && attempt.FirstRefusal)
        {
            logger.LogInformation(
                "Password sign-ins from {ClientAddress} are blocked for {RetryAfter} after {MaxAttempts} failed attempts.",
                address, attempt.RetryAfter, options.MaxAttempts);
        }

        return attempt;
    }

    public async Task<LoginAttempt> BeginTotpAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var attempt = await AcquireAsync(TotpPolicy, userId.ToString("N"), cancellationToken);
        if (attempt.Blocked && attempt.FirstRefusal)
        {
            logger.LogInformation(
                "Authenticator-code sign-in for user {UserId} is blocked for {RetryAfter} after {MaxAttempts} wrong codes.",
                userId, attempt.RetryAfter, options.MaxAttempts);
        }

        return attempt;
    }

    public Task ReturnAsync(LoginAttempt attempt, CancellationToken cancellationToken = default) =>
        attempt.CounterKey is { } key ? storage.ReleaseAsync(key, cancellationToken) : Task.CompletedTask;

    private async Task<LoginAttempt> AcquireAsync(string policy, string subject, CancellationToken cancellationToken)
    {
        if (!options.Enabled)
        {
            return new LoginAttempt(subject, null, false, TimeSpan.Zero);
        }

        var key = $"{keyPrefix}:{policy}:{subject}";
        var result = await storage.TryAcquireAsync(key, options.MaxAttempts, TimeSpan.FromSeconds(options.DurationSeconds), cancellationToken);
        return result.Allowed
            ? new LoginAttempt(subject, key, false, TimeSpan.Zero)
            : new LoginAttempt(subject, null, true, result.RetryAfter) { FirstRefusal = result.Count == options.MaxAttempts + 1L };
    }
}

public sealed record LoginAttempt(string Subject, string? CounterKey, bool Blocked, TimeSpan RetryAfter)
{
    public bool FirstRefusal { get; init; }
}
