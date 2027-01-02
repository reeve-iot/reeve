using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Reconciling;
using NSubstitute;

namespace Reeve.Tests.Shared;

internal sealed class IngestViewReads
{
    private readonly ConcurrentQueue<Guid> ids = new();

    public Guid[] Ids => ids.ToArray();

    public int Of(Guid logicalDeviceId) => ids.Count(id => id == logicalDeviceId);

    internal void Add(Guid logicalDeviceId) => ids.Enqueue(logicalDeviceId);
}

internal static partial class IngestViewCaching
{
    public static IServiceCollection AddIngestViewCaching(this IServiceCollection services)
    {
        services.TryAddSingleton<FakeClusterBus>();
        services.TryAddSingleton<IClusterBus>(sp => sp.GetRequiredService<FakeClusterBus>());
        services.TryAddSingleton<IConfigView<DeviceState>, FakeDeviceView>();
        services.TryAddSingleton<SettableConfigView<UtilityMeterState>>();
        services.TryAddSingleton<IConfigView<UtilityMeterState>>(sp => sp.GetRequiredService<SettableConfigView<UtilityMeterState>>());
        services.TryAddSingleton<DeltaUsageMeterIndex>();
        services.AddSingleton<IngestViewReads>();
        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
        {
            var reads = sp.GetRequiredService<IngestViewReads>();
            var scopes = sp.GetRequiredService<IServiceScopeFactory>();
            var cache = new DeviceIngestViewCache(
                async (id, ct) =>
                {
                    reads.Add(id);
                    await using var scope = scopes.CreateAsyncScope();
                    return await DeviceIngestView.LoadAsync(
                        scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), id, ct);
                },
                sp.GetRequiredService<ISystemClock>(),
                sp.GetRequiredService<IConfigView<DeviceState>>(),
                async (ids, ct) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    return await DeviceCapabilityRows.ReadAsync(
                        scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), ids, ct);
                });
            if (sp.GetRequiredService<IChangeChannel>() is ChangeChannel channel)
            {
                sp.GetRequiredService<IClusterBus>()
                    .Subscribe<ChangeMessage>(ClusterChannels.Changes, channel.ReceiveAsync, channel.ReconcileAsync);
            }

            return cache;
        });
        services.AddSingleton<IReplicaChangeFollower>(sp =>
            new DeviceIngestViewFollower(sp.GetRequiredService<DeviceIngestViewCache>));
        services.AddSingleton<IWriterChangeFollower>(sp =>
            new DeviceGrainResetFollower(sp.GetRequiredService<ILiveDeviceStates>));
        services.TryAddSingleton<IChangeChannel, ChangeChannel>();
        services.TryAddSingleton(sp => new ChangeInterceptor(
            sp.GetRequiredService<IChangeChannel>, NullLogger<ChangeInterceptor>.Instance));
        services.AddHeldHistory();
        AddLiveDeviceStates(services);
        services.TryAddSingleton(_ => new FakeLiveDeviceStates());
        services.TryAddSingleton<ILiveDeviceStates>(sp => sp.GetRequiredService<FakeLiveDeviceStates>());
        return services;
    }

    public static IServiceCollection AddHeldHistory(this IServiceCollection services)
    {
        services.TryAddSingleton<IHistoryStore, HistoryStore>();
        services.TryAddSingleton(sp => new HistoryWriter(
            sp.GetRequiredService<IHistoryStore>(),
            sp.GetRequiredService<TelemetryLastValues>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            NullLogger<HistoryWriter>.Instance,
            sp.GetService<Reeve.Application.Telemetry.DomainMetrics>()));
        return services;
    }

    static partial void AddLiveDeviceStates(IServiceCollection services);

    public static DbContextOptionsBuilder<ReeveDbContext> WithIngestViewCaching(
        this DbContextOptionsBuilder<ReeveDbContext> options, IServiceProvider services) =>
        options.AddChangeInterceptor(services.GetRequiredService<ChangeInterceptor>());

    public static DbContextOptionsBuilder WithIngestViewCaching(
        this DbContextOptionsBuilder options, IServiceProvider services) =>
        options.AddChangeInterceptor(services.GetRequiredService<ChangeInterceptor>());

    public static DeviceIngestViewCache Standalone(ISystemClock clock) => new(
        (_, _) => Task.FromResult<DeviceIngestView?>(null), clock, new FakeDeviceView());

    public static IServiceScopeFactory SinkScopeFactory(ISystemClock clock)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(Standalone(clock));
        provider.GetService(typeof(Reeve.Application.Devices.ModelChanges.IDeviceModelGate))
            .Returns(Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>());
        provider.GetService(typeof(ILiveDeviceStates)).Returns(new FakeLiveDeviceStates());
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }
}
