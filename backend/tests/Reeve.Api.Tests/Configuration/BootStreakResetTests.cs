using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Api.ClusterHost;
using Reeve.Api.Configuration;
using Reeve.Api.Hubs;

namespace Reeve.Api.Tests.Configuration;

public sealed class BootStreakResetTests
{
    [Fact]
    public async Task A_host_whose_reset_the_database_cannot_take_still_starts_and_ends_the_start_up_budget()
    {
        var time = new FakeTimeProvider();
        using var watchdog = new StartupWatchdog(time);
        var expired = false;
        watchdog.Start(TimeSpan.FromSeconds(60), () =>
        {
            expired = true;
            return Task.CompletedTask;
        });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = "replica-a",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1",
        }).Build();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<IHostedService>(new BootStreakReset(
            configuration, watchdog, Substitute.For<IHubContext<AdminUpdatesHub>>(), NullLogger<BootStreakReset>.Instance, 2));
        using var host = builder.Build();

        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(TimeSpan.FromMinutes(5));

        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested.Should().BeTrue();
        expired.Should().BeFalse();
        await host.StopAsync();
    }
}
