using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginFacadeLifetimeTests
{
    private const int Limit = 5;

    private static int Stored(IMemoryCache cache, int offered) =>
        Enumerable.Range(0, offered).Count(i => cache.TryGetValue($"k{i}", out _));

    [Fact]
    public void A_cache_entry_that_states_no_size_is_stored()
    {
        using var cache = new PluginMemoryCache(Limit);

        cache.Set("k", "v");

        cache.TryGetValue("k", out var value).Should().BeTrue();
        value.Should().Be("v");
    }

    [Fact]
    public void A_cache_does_not_grow_past_its_entry_limit()
    {
        using var cache = new PluginMemoryCache(Limit);

        for (var i = 0; i < 10 * Limit; i++)
            cache.Set($"k{i}", i);

        Stored(cache, 10 * Limit).Should().BeInRange(1, Limit);
    }

    [Fact]
    public void An_entry_that_states_a_size_counts_that_much_against_the_limit()
    {
        using var cache = new PluginMemoryCache(Limit);
        using (var big = cache.CreateEntry("big"))
        {
            big.Value = 1;
            big.Size = Limit;
        }
        cache.TryGetValue("big", out _).Should().BeTrue();

        cache.Set("small", 2);

        cache.TryGetValue("small", out _).Should().BeFalse("the stated size filled the cache");
    }

    [Fact]
    public void An_entrys_expiration_token_still_expires_it()
    {
        using var cache = new PluginMemoryCache(Limit);
        using var source = new CancellationTokenSource();
        cache.Set("k", "v", new MemoryCacheEntryOptions().AddExpirationToken(new CancellationChangeToken(source.Token)));
        cache.TryGetValue("k", out _).Should().BeTrue();

        source.Cancel();

        cache.TryGetValue("k", out _).Should().BeFalse();
    }

    [Fact]
    public void Two_caches_do_not_share_entries()
    {
        using var first = new PluginMemoryCache(Limit);
        using var second = new PluginMemoryCache(Limit);

        first.Set("k", "v");

        second.TryGetValue("k", out _).Should().BeFalse();
    }

    [Fact]
    public void An_entry_sized_through_the_options_counts_that_much_against_the_limit()
    {
        using var cache = new PluginMemoryCache(Limit);
        cache.Set("big", 1, new MemoryCacheEntryOptions { Size = Limit });

        cache.Set("small", 2);

        cache.TryGetValue("big", out _).Should().BeTrue();
        cache.TryGetValue("small", out _).Should().BeFalse("the size from the options filled the cache");
    }

    [Fact]
    public void Entries_that_state_a_size_of_zero_still_cannot_outgrow_the_limit()
    {
        using var cache = new PluginMemoryCache(Limit);

        for (var i = 0; i < 10 * Limit; i++)
            cache.Set($"k{i}", i, new MemoryCacheEntryOptions { Size = 0 });

        Stored(cache, 10 * Limit).Should().BeInRange(1, Limit);
    }

    [Fact]
    public void An_entry_with_a_past_absolute_expiration_is_not_stored()
    {
        using var cache = new PluginMemoryCache(Limit);

        cache.Set("k", "v", new MemoryCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.UtcNow.AddMinutes(-1) });

        cache.TryGetValue("k", out _).Should().BeFalse();
    }

    [Fact]
    public void An_entry_with_a_relative_expiration_expires()
    {
        var time = new FakeTimeProvider();
        using var cache = new PluginMemoryCache(Limit, time);
        cache.Set("k", "v", new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMilliseconds(20) });
        cache.TryGetValue("k", out _).Should().BeTrue("it has not outlived its expiration yet");

        time.Advance(TimeSpan.FromMilliseconds(21));

        cache.TryGetValue("k", out _).Should().BeFalse();
    }

    [Fact]
    public void An_entry_with_a_sliding_expiration_expires_when_left_unread()
    {
        var time = new FakeTimeProvider();
        using var cache = new PluginMemoryCache(Limit, time);
        cache.Set("k", "v", new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromMilliseconds(20) });
        time.Advance(TimeSpan.FromMilliseconds(15));
        cache.TryGetValue("k", out _).Should().BeTrue("a read inside the window slides it");

        time.Advance(TimeSpan.FromMilliseconds(21));

        cache.TryGetValue("k", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_post_eviction_callback_registered_on_an_entry_fires_when_it_is_removed()
    {
        using var cache = new PluginMemoryCache(Limit);
        var evicted = new TaskCompletionSource<EvictionReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.Set("k", "v", new MemoryCacheEntryOptions().RegisterPostEvictionCallback((_, _, reason, _) => evicted.TrySetResult(reason)));

        cache.Remove("k");

        (await evicted.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(EvictionReason.Removed);
    }

    [Fact]
    public async Task Entries_that_must_never_be_removed_survive_compaction_of_a_full_cache()
    {
        const int roomy = 100;
        using var cache = new PluginMemoryCache(roomy);
        for (var i = 0; i < roomy - 1; i++)
            cache.Set($"k{i}", i, new MemoryCacheEntryOptions { Priority = CacheItemPriority.NeverRemove });
        var compacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.Set("removable", 0, new MemoryCacheEntryOptions().RegisterPostEvictionCallback((_, _, _, _) => compacted.TrySetResult()));

        cache.Set("overflow", 1);
        await compacted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Stored(cache, roomy - 1).Should().Be(roomy - 1);
    }

    private static PluginHostServicesFactory FactoryOver(
        Func<IMemoryCache> cacheFactory, ISubFacadeWiring wiring, IAuditWriter? auditWriter = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(auditWriter ?? Substitute.For<IAuditWriter>());
        var sp = services.BuildServiceProvider();
        return new PluginHostServicesFactory(
            grantStore: Substitute.For<IPluginGrantStore>(),
            scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: cacheFactory,
            subFacadeWiring: wiring,
            replicaIdentity: new ReplicaIdentity(envReplicaId: "reeve-backend-0", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());
    }

    private static PluginHostServicesContext ConfigFlowContext(params string[] hosts) =>
        new(PluginHostServicesFlow.ConfigFlow, InstanceId: Guid.NewGuid(), IdIsPluginInstance: false, RepositoryId: Guid.NewGuid(),
            PluginTypeId: "acme.thermostat",
            Requested: new PluginManifestPermissions(
                hosts.Length == 0 ? [] : [PluginPermissions.HttpOutbound], [], [], hosts),
            SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance);

    [Fact]
    public async Task Disposing_the_facade_disposes_its_cache()
    {
        var cache = Substitute.For<IMemoryCache>();
        var factory = FactoryOver(() => cache, Substitute.For<ISubFacadeWiring>());
        var host = await factory.CreateAsync(ConfigFlowContext());

        await ((IAsyncDisposable)host).DisposeAsync();

        cache.Received(1).Dispose();
    }

    [Fact]
    public async Task Facades_built_by_the_factory_do_not_share_cache_entries()
    {
        var factory = FactoryOver(() => new PluginMemoryCache(Limit), Substitute.For<ISubFacadeWiring>());
        var first = await factory.CreateAsync(ConfigFlowContext());
        var second = await factory.CreateAsync(ConfigFlowContext());

        first.Cache.Set("k", "v");

        second.Cache.TryGetValue("k", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_facade_that_fails_to_wire_builds_no_cache()
    {
        var wiring = Substitute.For<ISubFacadeWiring>();
        wiring.Wire(default!, default!, default!, default!).ReturnsForAnyArgs(_ => throw new InvalidOperationException("wiring"));
        var cachesBuilt = 0;
        var factory = FactoryOver(() => { cachesBuilt++; return new PluginMemoryCache(Limit); }, wiring);

        var create = () => factory.CreateAsync(ConfigFlowContext());

        await create.Should().ThrowAsync<InvalidOperationException>();
        cachesBuilt.Should().Be(0);
    }

    [Fact]
    public async Task The_audit_sink_still_writes_after_the_facade_is_released()
    {
        var writer = Substitute.For<IAuditWriter>();
        var factory = FactoryOver(() => new PluginMemoryCache(Limit), Substitute.For<ISubFacadeWiring>(), writer);
        var host = await factory.CreateAsync(ConfigFlowContext());
        await ((IAsyncDisposable)host).DisposeAsync();

        await host.AuditSink.WriteAsync("matter.commission.succeeded", "PluginInstance");

        await writer.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin/acme.thermostat/matter.commission.succeeded"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Disposing_the_facade_releases_the_shared_http_handler()
    {
        var factory = FactoryOver(() => new PluginMemoryCache(Limit), RealWiring());
        var host = await factory.CreateAsync(ConfigFlowContext("example.test"));
        using var client = host.TryGet<IHttpEgress>()!.CreateHttpClient();

        await ((IAsyncDisposable)host).DisposeAsync();

        var send = () => client.GetAsync("https://example.test/");
        await send.Should().ThrowAsync<ObjectDisposedException>();
    }

    private static DefaultSubFacadeWiring RealWiring()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        var sp = services.BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        return new DefaultSubFacadeWiring(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new Reeve.Infrastructure.Security.OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
    }
}
