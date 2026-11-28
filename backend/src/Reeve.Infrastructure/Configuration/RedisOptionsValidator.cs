using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Configuration;

public sealed class RedisOptionsValidator : IValidateOptions<RedisOptions>
{
    public ValidateOptionsResult Validate(string? name, RedisOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail(
                $"{RedisOptions.SectionName}:{nameof(RedisOptions.ConnectionString)} is required: every Reeve host "
                + "keeps its sessions and coordination state in Redis, and there is no implicit localhost default.");
        }

        if (HasNoEndpoints(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail(
                $"{RedisOptions.SectionName}:{nameof(RedisOptions.ConnectionString)} must include at least one Redis endpoint.");
        }

        var key = $"{RedisOptions.SectionName}:{nameof(RedisOptions.SessionSlideIntervalMinutes)}";
        if (options.SessionSlideIntervalMinutes <= 0)
        {
            return ValidateOptionsResult.Fail($"{key} must be a positive number of minutes.");
        }

        var interval = TimeSpan.FromMinutes(options.SessionSlideIntervalMinutes);
        var sessionLifetime = TimeSpan.FromDays(options.SessionLifetimeDays);
        var cookieLifetime = SessionCookieAuthenticationHandler.CookieLifetime;
        var shortest = sessionLifetime < cookieLifetime ? sessionLifetime : cookieLifetime;

        return interval < shortest
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{key} ({options.SessionSlideIntervalMinutes}) must be below both the session lifetime "
                + $"({options.SessionLifetimeDays} days) and the session cookie lifetime ({cookieLifetime.TotalDays} days); "
                + "keep it far below them, since an idle session expires up to one interval early.");
    }

    private static bool HasNoEndpoints(string connectionString)
    {
        try
        {
            return ReeveRedisConfiguration.Parse(connectionString).EndPoints.Count == 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
