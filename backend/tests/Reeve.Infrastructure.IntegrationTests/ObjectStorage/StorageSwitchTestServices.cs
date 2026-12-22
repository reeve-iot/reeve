using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

internal static class StorageSwitchTestServices
{
    public static IServiceCollection AddStorageSwitch(this IServiceCollection services, string replicaId = "replica-1")
    {
        services.TryAddSingleton<IConfigView<ObjectStorageConfig>>(new SettableConfigView<ObjectStorageConfig>());
        services.TryAddSingleton<IManagedFeatures>(ManagedFeatureSet.None);
        services.TryAddSingleton<ObjectStorageProviderCatalog>();
        services.AddSingleton<FakeClusterBus>();
        services.AddSingleton<IClusterBus>(sp => sp.GetRequiredService<FakeClusterBus>());
        services.AddSingleton<StorageSwitchTime>();
        services.AddSingleton<TimeProvider>(sp => sp.GetRequiredService<StorageSwitchTime>());
        services.AddSingleton(new FakeBackendReplicas(replicaId));
        services.AddSingleton<IBackendReplicas>(sp => sp.GetRequiredService<FakeBackendReplicas>());
        services.AddSingleton<StorageSwitchPeers>();
        services.AddSingleton<IReplicaRequests>(sp => sp.GetRequiredService<StorageSwitchPeers>());
        services.AddSingleton<ObjectStorageStateCache>();
        services.AddSingleton<ObjectStorageStateFollower>();
        services.AddSingleton<PrepareStorageSwitchHandler>();
        services.AddSingleton<ObjectStorageMigrationEngine>();
        return services;
    }
}

internal sealed class StorageSwitchPeers(FakeBackendReplicas replicas, PrepareStorageSwitchHandler own) : IReplicaRequests
{
    private readonly Dictionary<string, Func<PrepareStorageSwitch, CancellationToken, Task<ReplicaAnswer<StorageSwitchReadiness>>>> answers = [];

    public void Add(ObjectStorageReplica peer) => Add(
        peer.ReplicaId,
        async (request, ct) => new ReplicaAnswer<StorageSwitchReadiness>.Answered(
            await peer.Services.GetRequiredService<PrepareStorageSwitchHandler>().HandleAsync(request, ct)));

    public void Add(string replicaId, ReplicaAnswer<StorageSwitchReadiness> answer) => Add(replicaId, (_, _) => Task.FromResult(answer));

    public async Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(
        string replicaId, TRequest request, TimeSpan timeout, CancellationToken ct)
    {
        var prepare = (PrepareStorageSwitch)(object)request!;
        var answer = replicaId == replicas.Self.ReplicaId
            ? new ReplicaAnswer<StorageSwitchReadiness>.Answered(await own.HandleAsync(prepare, ct))
            : await answers[replicaId](prepare, ct);
        return (ReplicaAnswer<TAnswer>)(object)answer;
    }

    private void Add(string replicaId, Func<PrepareStorageSwitch, CancellationToken, Task<ReplicaAnswer<StorageSwitchReadiness>>> answer)
    {
        answers[replicaId] = answer;
        replicas.Active = [.. replicas.Active, new ReplicaInfo(replicaId, "test", "127.0.0.1", DateTimeOffset.UnixEpoch)];
    }
}

internal sealed class StorageSwitchTime : TimeProvider
{
    public Func<Task>? DuringWait { get; set; }

    public List<TimeSpan> Waits { get; } = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Waits.Add(dueTime);
        if (DuringWait is not { } during)
        {
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }

        var timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        _ = Task.Run(async () =>
        {
            await during();
            timer.Change(TimeSpan.Zero, period);
        });
        return timer;
    }
}
