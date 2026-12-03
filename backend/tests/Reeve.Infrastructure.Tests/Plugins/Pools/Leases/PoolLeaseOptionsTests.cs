using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

public sealed class PoolLeaseOptionsTests
{
    private static ClusterMutexOptions Mutex(double timeToLive, double renewInterval) =>
        new() { TimeToLive = TimeSpan.FromSeconds(timeToLive), RenewInterval = TimeSpan.FromSeconds(renewInterval) };

    private static IOptions<ClusterMutexOptions> Resolve(ClusterMutexOptions mutex, double safetyMargin, params string[] pooledTypes)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(new PluginPoolsOptions { Default = new DefaultPoolOptions { Types = pooledTypes } }));
        services.AddSingleton(Options.Create(new ClusterOptions { SafetyMargin = TimeSpan.FromSeconds(safetyMargin) }));
        services.AddOptions<ClusterMutexOptions>().Configure(options =>
        {
            options.TimeToLive = mutex.TimeToLive;
            options.RenewInterval = mutex.RenewInterval;
        });
        services.AddPoolLeases();
        return services.BuildServiceProvider().GetRequiredService<IOptions<ClusterMutexOptions>>();
    }

    [Fact]
    public void The_default_mutex_timing_is_accepted()
    {
        var options = Resolve(new ClusterMutexOptions(), 3);

        options.Value.TimeToLive.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void A_timing_that_leaves_exactly_12_seconds_after_a_renewal_is_accepted()
    {
        var options = Resolve(Mutex(30, 15), 3, "example.type");

        options.Value.RenewInterval.Should().Be(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void A_start_is_refused_when_a_renewal_leaves_under_twelve_seconds()
    {
        var options = Resolve(Mutex(30, 16), 3, "example.type");

        var read = () => options.Value;

        read.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain(
            "ClusterMutex leaves 11 s of validity after a renewal interval; pooled plugins check their connection leases every 5 s and need at least 12 s.");
    }

    [Fact]
    public void A_timing_that_leaves_under_12_seconds_after_a_renewal_is_refused_with_a_message_that_names_both_numbers()
    {
        var options = Resolve(Mutex(15, 4), 3, "example.type");

        var read = () => options.Value;

        read.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain(
            "ClusterMutex leaves 8 s of validity after a renewal interval; pooled plugins check their connection leases every 5 s and need at least 12 s.");
    }

    [Fact]
    public void A_timing_under_12_seconds_is_accepted_when_no_type_runs_in_a_pool()
    {
        var options = Resolve(Mutex(15, 4), 3);

        options.Value.TimeToLive.Should().Be(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void The_safety_margin_counts_against_the_validity()
    {
        var options = Resolve(Mutex(30, 10), 11, "example.type");

        var read = () => options.Value;

        read.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("ClusterMutex leaves 9 s of validity");
    }
}
