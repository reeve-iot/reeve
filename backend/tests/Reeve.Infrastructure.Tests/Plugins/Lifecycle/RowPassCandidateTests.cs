using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class RowPassCandidateTests : PluginInstanceManagerExitTestBase
{
    private readonly string _database = "row_pass_candidates_" + Guid.NewGuid().ToString("N");
    private readonly ScriptedRowStore _rows = new();

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    public async Task A_start_that_publishes_between_the_candidate_snapshots_is_still_stopped_by_a_disabled_row()
    {
        _rows.Cooperative = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = NewManager(new GatedFactory(entered, release.Task));
        var id = Guid.NewGuid();
        var start = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        IRunningPluginInstances real = manager;
        var readSeq = real.NextReadSequence();
        var instances = new PublishesAfterRunningSnapshot(manager, release, start);
        var reconciler = new PluginInstanceRowReconciler(instances, NullLogger<PluginInstanceRowReconciler>.Instance);
        var disabled = PluginInstanceState.Build([(id, TypeId, false, 1L)], null);

        var pass = await reconciler.ReconcileFromStateAsync(disabled, readSeq, _ => true, default).WaitAsync(ScriptedRowStore.Guard);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);

        instances.Published.Should().BeTrue("the start must have published while the pass was collecting its candidates");
        pass.Acted.Should().Be(1, "the start read its row before the pass's stamp, so the disabled row stops it");
        manager.IsInstanceRunning(id).Should().BeFalse();
    }

    private sealed class PublishesAfterRunningSnapshot(
        PluginInstanceManager manager, TaskCompletionSource release, Task<CallResult> start) : IRunningPluginInstances
    {
        private readonly IRunningPluginInstances _inner = manager;

        public bool Published { get; private set; }

        public IReadOnlyList<RunningInstanceRevision> RunningRevisions()
        {
            var snapshot = _inner.RunningRevisions();
            release.TrySetResult();
            start.Wait(ScriptedRowStore.Guard).Should().BeTrue();
            Published = true;
            return snapshot;
        }

        public long NextReadSequence() => _inner.NextReadSequence();

        public IReadOnlyCollection<Guid> FaultedNotRunning() => _inner.FaultedNotRunning();

        public IReadOnlyCollection<Guid> PendingStarts() => _inner.PendingStarts();

        public bool TryRequestStopIfStale(Guid instanceId, long readSeq, out Task<PluginInstanceManager.LaneAnswer> completion) =>
            _inner.TryRequestStopIfStale(instanceId, readSeq, out completion);

        public bool TryRequestRestartIfBehind(Guid instanceId, long storedRevision, long readSeq, out Task<PluginInstanceManager.LaneAnswer> completion) =>
            _inner.TryRequestRestartIfBehind(instanceId, storedRevision, readSeq, out completion);

        public void RequestForget(Guid instanceId) => _inner.RequestForget(instanceId);
    }

    private sealed class GatedPlugin(TaskCompletionSource entered, Task release) : IReevePlugin
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class GatedFactory(TaskCompletionSource entered, Task release) : IPluginFactory
    {
        public string PluginTypeId => TypeId;
        public string DisplayName => "Gated";
        public string Description => "Builds a plugin whose start waits for the test.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new GatedPlugin(entered, release);
    }
}
