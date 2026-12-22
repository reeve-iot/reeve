using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientSupervisorTests : IAsyncLifetime
{
    private static readonly Dictionary<string, string> Hashes = new() { ["garage"] = "0123456789abcdef0123456789abcdef" };

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
    private readonly FakePluginConfigView generations = new();
    private readonly FakePoolClientFactory factory;
    private readonly PoolClients clients;
    private readonly PoolClientSupervisor supervisor;

    public PoolClientSupervisorTests()
    {
        factory = new FakePoolClientFactory(clock);
        clients = new PoolClients(factory, PoolClientSettings.Default, clock, NullLogger<PoolClients>.Instance);
        supervisor = new PoolClientSupervisor(clients, Stores(), generations, clock, NullLogger<PoolClientSupervisor>.Instance);
    }

    private static PoolClusterStores Stores() =>
        new(Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.OrleansStore.OrleansDatabaseOptions()), NullLoggerFactory.Instance);

    private void SetPools(IReadOnlyDictionary<string, string> hashes)
    {
        generations.Publish(pools: PluginPoolState.Build([.. hashes.Select(pair => new PluginPool(pair.Key, pair.Key, pair.Value, clock.GetUtcNow()))], null));
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await supervisor.StopAsync(CancellationToken.None);
        supervisor.Dispose();
    }

    [Fact]
    public async Task Every_pool_gets_a_client_built_with_the_fingerprint_of_its_token_hash()
    {
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await CreatedAsync(1);

        var client = factory.Created.Single();
        client.PoolId.Should().Be("garage");
        client.Fingerprint.Should().Be(PoolTokenFingerprint.OfHash(Hashes["garage"]));
    }

    [Fact]
    public async Task The_clients_are_created_once_the_configuration_is_loaded()
    {
        await supervisor.StartAsync(CancellationToken.None);
        factory.Created.Should().BeEmpty();

        SetPools(Hashes);
        supervisor.Offer();

        await CreatedAsync(1);
    }

    [Fact]
    public async Task A_replica_host_whose_run_already_disposed_its_container_is_stopped_again_by_its_retirement_without_failing()
    {
        SetPools(Hashes);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton(_ => clients);
        builder.Services.AddSingleton(services => new PoolClientSupervisor(services.GetRequiredService<PoolClients>(), Stores(), generations, clock, NullLogger<PoolClientSupervisor>.Instance));
        builder.Services.AddHostedService(services => services.GetRequiredService<PoolClientSupervisor>());
        using var host = builder.Build();
        var running = host.RunAsync();
        await CreatedAsync(1);

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await running;
        var retiring = () => host.StopAsync(CancellationToken.None);

        await retiring.Should().NotThrowAsync();
        factory.Created.Should().ContainSingle().Which.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_stopped_supervisor_has_closed_its_clients()
    {
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await CreatedAsync(1);

        await supervisor.StopAsync(CancellationToken.None);

        factory.Created.Single().Disposed.Should().BeTrue();
        clients.For("garage").Should().BeOfType<PoolClientResult.Unknown>();
    }

    [Fact]
    public async Task A_new_state_of_the_pools_is_applied_and_the_clients_that_stay_are_kept()
    {
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await CreatedAsync(1);

        SetPools(new Dictionary<string, string> { ["garage"] = Hashes["garage"], ["edge"] = "fedcba9876543210fedcba9876543210" });
        supervisor.Offer();
        await CreatedAsync(2);

        factory.Created.Select(client => client.PoolId).Should().Equal("garage", "edge");
        factory.Created.Should().OnlyContain(client => !client.Disposed);
    }

    [Fact]
    public async Task A_creation_that_failed_is_tried_again_after_the_recheck_interval()
    {
        var failing = true;
        factory.Refusal = _ => failing ? new InvalidOperationException("authority unavailable") : null;
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await Spin.UntilAsync(() => clients.For("garage") is PoolClientResult.NotConnected);
        factory.Created.Should().BeEmpty();

        failing = false;
        await Spin.UntilAsync(() =>
        {
            clock.Advance(PoolClientSupervisor.Recheck);
            return factory.Created.Count == 1;
        });
    }

    private Task CreatedAsync(int count) => Spin.UntilAsync(() => factory.Created.Count == count);
}
