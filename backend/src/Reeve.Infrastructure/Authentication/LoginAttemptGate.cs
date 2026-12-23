using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Authentication;

public sealed partial class LoginAttemptGate(
    ISystemClock clock,
    IOptions<LoginLockoutOptions> lockoutOptions,
    ILogger<LoginAttemptGate> logger)
{
    public const string Policy = "login-failures";
    public const string TotpPolicy = "totp-failures";

    internal const int MaxTrackedSubjects = 10_000;

    private readonly LoginLockoutOptions options = lockoutOptions.Value;

    [SingleNodeState("Failed sign-ins per address or account on this replica; the limit counts per replica.")]
    private readonly Dictionary<string, Window> windows = new(StringComparer.Ordinal);
    private readonly Queue<string> openedOrder = new();
    private readonly Lock gate = new();

    public Task<LoginAttempt> BeginAsync(IPAddress? clientAddress, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var address = ClientAddressKey.From(clientAddress);
        var attempt = Acquire(Policy, address);
        if (attempt.FirstRefusal)
        {
            LogPasswordSignInBlocked(logger, address, attempt.RetryAfter, options.MaxAttempts);
        }

        return Task.FromResult(attempt);
    }

    public Task<LoginAttempt> BeginTotpAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var attempt = Acquire(TotpPolicy, userId.ToString("N"));
        if (attempt.FirstRefusal)
        {
            LogCodeSignInBlocked(logger, userId, attempt.RetryAfter, options.MaxAttempts);
        }

        return Task.FromResult(attempt);
    }

    public Task ReturnAsync(LoginAttempt attempt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (attempt.CounterKey is { } key)
        {
            lock (gate)
            {
                if (windows.TryGetValue(key, out var window) && window.Count > 0)
                {
                    window.Count--;
                }
            }
        }

        return Task.CompletedTask;
    }

    private LoginAttempt Acquire(string policy, string subject)
    {
        if (!options.Enabled)
        {
            return new LoginAttempt(subject, null, false, TimeSpan.Zero);
        }

        var key = $"{policy}:{subject}";
        var now = clock.UtcNow;
        lock (gate)
        {
            while (openedOrder.TryPeek(out var oldest) && windows[oldest].EndsAt <= now)
            {
                ForgetOldest();
            }

            if (!windows.TryGetValue(key, out var window))
            {
                if (windows.Count == MaxTrackedSubjects)
                {
                    ForgetOldest();
                }

                window = new Window(now.AddSeconds(options.DurationSeconds));
                windows.Add(key, window);
                openedOrder.Enqueue(key);
            }

            window.Count++;
            return window.Count <= options.MaxAttempts
                ? new LoginAttempt(subject, key, false, TimeSpan.Zero)
                : new LoginAttempt(subject, null, true, window.EndsAt - now) { FirstRefusal = window.Count == options.MaxAttempts + 1L };
        }
    }

    internal void ResetForTest()
    {
        lock (gate)
        {
            windows.Clear();
            openedOrder.Clear();
        }
    }

    private void ForgetOldest() => windows.Remove(openedOrder.Dequeue());

    [LoggerMessage(Level = LogLevel.Information, Message = "Password sign-ins from {ClientAddress} are blocked for {RetryAfter} after {MaxAttempts} failed attempts.")]
    private static partial void LogPasswordSignInBlocked(ILogger logger, string clientAddress, TimeSpan retryAfter, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Information, Message = "Authenticator-code sign-in for user {UserId} is blocked for {RetryAfter} after {MaxAttempts} wrong codes.")]
    private static partial void LogCodeSignInBlocked(ILogger logger, Guid userId, TimeSpan retryAfter, int maxAttempts);

    private sealed class Window(DateTimeOffset endsAt)
    {
        public DateTimeOffset EndsAt { get; } = endsAt;

        public long Count { get; set; }
    }
}

public sealed record LoginAttempt(string Subject, string? CounterKey, bool Blocked, TimeSpan RetryAfter)
{
    public bool FirstRefusal { get; init; }
}
