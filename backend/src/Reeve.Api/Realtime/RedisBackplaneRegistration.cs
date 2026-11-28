using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;
using SignalRRedisOptions = Microsoft.AspNetCore.SignalR.StackExchangeRedis.RedisOptions;
using ReeveRedisOptions = Reeve.Infrastructure.Configuration.RedisOptions;

namespace Reeve.Api.Realtime;

public static class RedisBackplaneRegistration
{
    private const string ConnectionStringKey =
        ReeveRedisOptions.SectionName + ":" + nameof(ReeveRedisOptions.ConnectionString);

    public static ISignalRServerBuilder AddReeveRedisBackplane(this ISignalRServerBuilder builder)
    {
        builder.AddStackExchangeRedis();
        builder.Services
            .AddOptions<SignalRRedisOptions>()
            .Configure<IConfiguration>((backplane, configuration) =>
            {
                if (TryParse(configuration[ConnectionStringKey], out var endpoint))
                {
                    backplane.Configuration = endpoint;
                    return;
                }

                backplane.ConnectionFactory = _ => Task.FromException<IConnectionMultiplexer>(
                    new InvalidOperationException(
                        $"{ConnectionStringKey} is missing or malformed, so the SignalR backplane has nothing to connect to."));
            });
        return builder;
    }

    private static bool TryParse(string? connectionString, out ConfigurationOptions endpoint)
    {
        endpoint = null!;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        try
        {
            endpoint = ReeveRedisConfiguration.Parse(connectionString);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
