using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PoolSessionLossCleanupTests : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private const string ExtraPool = "extra";

    private readonly ControllableReplicas replicas = new();
    private readonly RecordingCleanup cleanup = new();
    private readonly PooledBindings bindings;
    private readonly IExternalPoolSessions sessions = Substitute.For<IExternalPoolSessions>();
    private readonly List<PoolSessionLossCleanup> services = [];

    public PoolSessionLossCleanupTests() => bindings = new PooledBindings([cleanup], NullLogger<PooledBindings>.Instance);

    [Fact]
    public async Task The_bindings_of_a_lost_session_end_of_every_kind_and_the_bindings_of_other_replicas_stand()
    {
        var replica = replicas.Publish();
        var instance = Bind(replica.ReplicaId, PooledBindingKind.Instance);
        var types = new[] { Bind(replica.ReplicaId, PooledBindingKind.Type), Bind(replica.ReplicaId, PooledBindingKind.Type) };
        var elsewhere = Bind(PoolReplicaId.New(), PooledBindingKind.Instance);
        await StartedAsync();
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await cleanup.WhenCalledAsync(3, HangGuard);

        instance.Ended.IsCancellationRequested.Should().BeTrue();
        types.Should().OnlyContain(type => type.Ended.IsCancellationRequested);
        elsewhere.Ended.IsCancellationRequested.Should().BeFalse();
        bindings.FindInstance(elsewhere.SubjectId, elsewhere.ReplicaId).Should().BeSameAs(elsewhere);
    }

    [Fact]
    public async Task With_two_pools_published_the_loss_of_one_ends_only_the_bindings_of_its_replica()
    {
        var lost = replicas.PublishIn(ExtraPool);
        var kept = replicas.Publish();
        var ended = Bind(lost.ReplicaId, PooledBindingKind.Instance);
        var standing = Bind(kept.ReplicaId, PooledBindingKind.Instance);
        await StartedAsync();
        await replicas.ObservedAsync(lost).WaitAsync(HangGuard);
        await replicas.ObservedAsync(kept).WaitAsync(HangGuard);

        await replicas.LoseAsync(lost);
        await cleanup.WhenCalledAsync(1, HangGuard);

        ended.Ended.IsCancellationRequested.Should().BeTrue();
        standing.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task The_loss_of_a_session_names_its_own_pool_in_a_Warning()
    {
        var replica = replicas.PublishIn(ExtraPool);
        Bind(replica.ReplicaId, PooledBindingKind.Instance);
        var logger = new RecordingLogger<PoolSessionLossCleanup>();
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);

        var entry = await logger.WaitForAsync($"session of pool {ExtraPool} was lost", HangGuard);
        entry.Should().NotBeNull();
        entry!.Value.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task A_session_the_backend_closed_is_logged_at_Information_with_the_reason()
    {
        var replica = replicas.PublishIn(ExtraPool);
        Bind(replica.ReplicaId, PooledBindingKind.Instance);
        sessions.TryTakeCloseReason(replica.ReplicaId, out Arg.Any<string?>())
            .Returns(call =>
            {
                call[1] = "its token was rotated";
                return true;
            });
        var logger = new RecordingLogger<PoolSessionLossCleanup>();
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await logger.WaitForAsync($"The session of pool {ExtraPool} was closed", HangGuard);

        var line = logger.Entries.Single(entry => entry.Message.StartsWith($"The session of pool {ExtraPool} was ", StringComparison.Ordinal));
        line.Level.Should().Be(LogLevel.Information);
        line.Message.Should().Contain("its token was rotated");
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_session_published_before_the_service_started_is_observed()
    {
        var replica = replicas.PublishIn(ExtraPool);
        var binding = Bind(replica.ReplicaId, PooledBindingKind.Type);
        var service = await StartedAsync();
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await cleanup.WhenCalledAsync(1, HangGuard);
        await service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        binding.Ended.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_publish_racing_the_start_of_the_service_is_observed_exactly_once()
    {
        var directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
        using var lost = new CancellationTokenSource();
        var replica = new PoolReplica(ExtraPool, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), lost.Token);
        Bind(replica.ReplicaId, PooledBindingKind.Instance);
        var logger = new RecordingLogger<PoolSessionLossCleanup>();
        var spy = new ObservedReplicas(directory);
        var service = new PoolSessionLossCleanup(spy, bindings, sessions, logger);
        services.Add(service);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishing = Task.Run(async () =>
        {
            await go.Task;
            return directory.Publish(replica, _ => { }, lost.Token);
        });
        var starting = Task.Run(async () =>
        {
            await go.Task;
            await service.StartAsync(CancellationToken.None);
        });

        go.SetResult();
        await Task.WhenAll(publishing, starting).WaitAsync(HangGuard);
        await spy.FirstServedAsync(HangGuard);
        await lost.CancelAsync();
        await cleanup.WhenCalledAsync(1, HangGuard);
        await service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        logger.Entries.Count(entry => entry.Message.StartsWith($"The session of pool {ExtraPool} was lost")).Should().Be(1);
        (await publishing).Dispose();
    }

    [Fact]
    public async Task No_binding_ends_after_the_service_is_stopped()
    {
        var replica = replicas.Publish();
        var binding = Bind(replica.ReplicaId, PooledBindingKind.Instance);
        var service = await StartedAsync();
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await service.StopAsync(CancellationToken.None);
        await replicas.LoseAsync(replica);

        binding.Ended.IsCancellationRequested.Should().BeFalse();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in services)
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }

        replicas.Dispose();
    }

    private async Task<PoolSessionLossCleanup> StartedAsync(ILogger<PoolSessionLossCleanup>? logger = null)
    {
        var service = new PoolSessionLossCleanup(replicas, bindings, sessions, logger ?? NullLogger<PoolSessionLossCleanup>.Instance);
        services.Add(service);
        await service.StartAsync(CancellationToken.None);
        return service;
    }

    private PooledBinding Bind(PoolReplicaId replicaId, PooledBindingKind kind)
    {
        var binding = new PooledBinding(kind, "fixture.plugin", Guid.NewGuid(), replicaId, Substitute.For<IPluginHostServices>());
        bindings.Bind(binding);
        return binding;
    }
}
