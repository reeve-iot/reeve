using System.Collections.Concurrent;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class InMemoryRedis
{
    private readonly ConcurrentDictionary<string, string> store = new(StringComparer.Ordinal);

    public InMemoryRedis()
    {
        var database = Substitute.For<IDatabase>();
        database.StringSetAsync(
                Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(call =>
            {
                var key = ((RedisKey)call[0]).ToString();
                var value = ((RedisValue)call[1]).ToString();
                if ((When)call[4] == When.NotExists)
                {
                    return Task.FromResult(store.TryAdd(key, value));
                }

                store[key] = value;
                return Task.FromResult(true);
            });
        database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(call => Task.FromResult(store.TryGetValue(((RedisKey)call[0]).ToString(), out var value) ? (RedisValue)value : RedisValue.Null));
        database.StringGetDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(call => Task.FromResult(store.TryRemove(((RedisKey)call[0]).ToString(), out var value) ? (RedisValue)value : RedisValue.Null));
        database.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(call => Task.FromResult(store.TryRemove(((RedisKey)call[0]).ToString(), out _)));
        Connection = Substitute.For<IConnectionMultiplexer>();
        Connection.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(database);
    }

    public IConnectionMultiplexer Connection { get; }

    public string? Find(string key) => store.TryGetValue(key, out var value) ? value : null;
}

internal sealed class FixedGrantStore(IReadOnlyCollection<string> codes) : IPluginGrantStore
{
    public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
        Guid repositoryId, string pluginTypeId, CancellationToken ct) =>
        Task.FromResult<(IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?>((codes, [], []));
}

internal static class EndToEndHostServices
{
    public static PluginHostServicesFactory Create(IServiceScopeFactory scopes, IPluginGrantStore grants, IConnectionMultiplexer redis)
    {
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var ssrfGuard = new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        var wiring = new DefaultSubFacadeWiring(
            scopes,
            redis,
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            ssrfGuard,
            ssrfOptions,
            HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
        return new PluginHostServicesFactory(
            grants,
            scopes,
            new EphemeralDataProtectionProvider(),
            () => new MemoryCache(new MemoryCacheOptions()),
            wiring,
            new ReplicaIdentity(envReplicaId: "backend-replica", configuredReplicaId: null),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());
    }
}
