using StackExchange.Redis;

namespace Reeve.Infrastructure.Configuration;

public static class ReeveRedisConfiguration
{
    public static IConnectionMultiplexer Connect(string connectionString, bool? abortOnConnectFail = null)
    {
        var options = Parse(connectionString);
        if (abortOnConnectFail.HasValue)
        {
            options.AbortOnConnectFail = abortOnConnectFail.Value;
        }

        return ConnectionMultiplexer.Connect(options);
    }

    public static async Task<IConnectionMultiplexer> ConnectAsync(
        string connectionString,
        Action<ConfigurationOptions>? configure = null)
    {
        var options = Parse(connectionString);
        configure?.Invoke(options);
        options.IncludeDetailInExceptions = false;
        options.IncludePerformanceCountersInExceptions = false;
        return await ConnectionMultiplexer.ConnectAsync(options);
    }

    public static ConfigurationOptions Parse(string connectionString)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.IncludeDetailInExceptions = false;
        options.IncludePerformanceCountersInExceptions = false;
        return options;
    }
}
