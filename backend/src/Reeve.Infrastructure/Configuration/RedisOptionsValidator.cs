using Microsoft.Extensions.Options;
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
                + "keeps its coordination state in Redis, and there is no implicit localhost default.");
        }

        if (HasNoEndpoints(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail(
                $"{RedisOptions.SectionName}:{nameof(RedisOptions.ConnectionString)} must include at least one Redis endpoint.");
        }

        return ValidateOptionsResult.Success;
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
