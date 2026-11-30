using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using SignalRRedisOptions = Microsoft.AspNetCore.SignalR.StackExchangeRedis.RedisOptions;
using ReeveRedisOptions = Reeve.Infrastructure.Configuration.RedisOptions;

namespace Reeve.Api.Tests.Realtime;

public sealed class RedisBackplaneRegistrationTests
{
    private static (IServiceCollection Services, ConfigurationManager Configuration) Composed()
    {
        var configuration = new ConfigurationManager();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddOptions<ReeveRedisOptions>().Bind(configuration.GetSection(ReeveRedisOptions.SectionName));
        services.AddSignalR().AddReeveRedisBackplane();
        return (services, configuration);
    }

    [Fact]
    public void The_backplane_dials_the_endpoint_configured_after_composition()
    {
        var (services, configuration) = Composed();
        configuration["Redis:ConnectionString"] = "redis.example:6380";

        using var provider = services.BuildServiceProvider();
        var backplane = provider.GetRequiredService<IOptions<SignalRRedisOptions>>().Value;

        backplane.Configuration.EndPoints.Should().ContainSingle()
            .Which.Should().BeOfType<DnsEndPoint>().Which.Host.Should().Be("redis.example");
    }

    [Fact]
    public void The_backplane_options_disable_exception_details()
    {
        var (services, configuration) = Composed();
        configuration["Redis:ConnectionString"] = "redis.example:6380";

        using var provider = services.BuildServiceProvider();
        var backplane = provider.GetRequiredService<IOptions<SignalRRedisOptions>>().Value;

        backplane.Configuration.IncludeDetailInExceptions.Should().BeFalse();
        backplane.Configuration.IncludePerformanceCountersInExceptions.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("127.0.0.1:1,notAnOption=1")]
    public async Task A_key_that_host_start_refuses_builds_the_hub_and_refuses_only_when_the_backplane_connects(
        string? connectionString)
    {
        var (services, configuration) = Composed();
        configuration["Redis:ConnectionString"] = connectionString;
        using var provider = services.BuildServiceProvider();

        var build = () => provider.GetRequiredService<HubLifetimeManager<DeviceUpdatesHub>>();

        build.Should().NotThrow();
        var backplane = provider.GetRequiredService<IOptions<SignalRRedisOptions>>().Value;
        backplane.ConnectionFactory.Should().NotBeNull("an unconfigured backplane would dial a localhost Redis");
        var connect = () => backplane.ConnectionFactory!(TextWriter.Null);
        (await connect.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Redis:ConnectionString");
    }

    [Fact]
    public void Hub_messages_go_through_redis_on_every_host()
    {
        var (services, configuration) = Composed();
        configuration["Redis:ConnectionString"] = "127.0.0.1:1,abortConnect=false,connectTimeout=100";

        using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<HubLifetimeManager<DeviceUpdatesHub>>();

        manager.GetType().Name.Should().StartWith("RedisHubLifetimeManager",
            "an in-memory lifetime manager would deliver a hub message only to the replica that sent it");
    }
}
