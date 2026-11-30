using AuditEntry = Reeve.Workloads.Abstractions.WorkloadAuditEntry;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;
using Reeve.Workloads.Testing;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Core.Providers;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadProviderSwitchServiceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private const string PluginTypeId = "acme.zwave";
    private const string WorkloadId = "controller";

    private readonly RecordingInstanceRepository repository = new();
    private readonly FakeClusterBus bus = new();
    private readonly StubIntentProvider intentProvider = new();
    private readonly RecordingTakeoverRenderer renderer;
    private readonly RecordingOwnershipReleaser releaser;
    private readonly RecordingAuditWriter audit = new();
    private readonly GrantingLockProvider lockProvider = new();
    private readonly List<string> callOrder = new();

    public WorkloadProviderSwitchServiceTests()
    {
        renderer = new RecordingTakeoverRenderer(callOrder);
        releaser = new RecordingOwnershipReleaser(callOrder);
    }

    private WorkloadProviderSwitchService CreateService()
        => new(repository, ShippedProviders, intentProvider, renderer, releaser, lockProvider, bus, audit, new FixedClock(Now),
            NullLogger<WorkloadProviderSwitchService>.Instance);

    private static readonly WorkloadProviderRegistry ShippedProviders = new WorkloadProviderRegistry(
        [
            new InMemoryWorkloadProvider(KubernetesProvider.Descriptor),
            new InMemoryWorkloadProvider(DockerProvider.Descriptor),
            new InMemoryWorkloadProvider(ManualProvider.Descriptor),
        ]);

    private WorkloadInstance SeedHealthyManaged(
        WorkloadProviderId? provider = null,
        WorkloadInstanceState finalState = WorkloadInstanceState.Healthy)
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), PluginTypeId, WorkloadId, Now);
        instance.SetProvider(provider ?? KubernetesProvider.Id, Now);
        instance.SetAppliedSpecHash("sha256:applied", Now);
        instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, Now);
        instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, Now);
        if (finalState == WorkloadInstanceState.Degraded)
        {
            instance.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.HealthLost, null, Now);
        }

        repository.AddAsync(instance).GetAwaiter().GetResult();
        return instance;
    }

    private async Task<WorkloadInstance> ReloadAsync(Guid id) => (await repository.GetByIdAsync(id))!;

    [Fact]
    public async Task Happy_path_switches_to_manual_releases_ownership_without_deleting_runtime()
    {
        var instance = SeedHealthyManaged();

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.Success);

        var stored = await ReloadAsync(instance.Id);
        stored.State.Should().Be(WorkloadInstanceState.ExternallyManaged);
        stored.Provider.Should().Be(KubernetesProvider.Id,
            "the switch flips STATE only and PRESERVES the original managed provider (state-based ownership — so re-adoption re-establishes the SAME provider and volume names stay byte-identical)");
        stored.State.Should().NotBe(WorkloadInstanceState.Terminating);
        releaser.ReleaseCalls.Should().Be(1, "ownership was RELEASED (not torn down)");
        releaser.LastProvider.Should().Be(KubernetesProvider.Id, "the release runs against the ORIGINAL managed provider, before the DB flip to Manual");
        renderer.RenderCalls.Should().Be(1, "the manual-takeover artifacts are rendered first");
        audit.Entries.Should().ContainSingle(e => e.Action == "workloads.provider.switched-to-manual");
        bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.WorkloadReconcileRequest);
    }

    [Fact]
    public async Task Happy_path_from_degraded_also_switches()
    {
        var instance = SeedHealthyManaged(finalState: WorkloadInstanceState.Degraded);

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.Success);
        (await ReloadAsync(instance.Id)).State.Should().Be(WorkloadInstanceState.ExternallyManaged);
    }

    [Fact]
    public async Task Terminal_commit_is_not_cancellable_a_cancel_after_release_still_lands_ExternallyManaged()
    {
        var instance = SeedHealthyManaged();
        using var cts = new CancellationTokenSource();
        releaser.OnRelease = _ => cts.Cancel();

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), cts.Token);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.Success,
            "the terminal commit uses CancellationToken.None, so a cancel after release cannot fail the committed switch (site 8)");
        var stored = await ReloadAsync(instance.Id);
        stored.State.Should().Be(WorkloadInstanceState.ExternallyManaged,
            "a cancelled request can NEVER strand the row in Switching — the terminal ownership commit is not cancellable (site 8)");
        stored.State.Should().NotBe(WorkloadInstanceState.Switching);
        stored.Provider.Should().Be(KubernetesProvider.Id, "the disown PRESERVES the managed provider");
    }

    [Fact]
    public async Task In_band_disown_failure_unwinds_to_managed_and_deletes_nothing()
    {
        var instance = SeedHealthyManaged();
        releaser.Throw = new InvalidOperationException("SSA label strip failed");

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.Failed);

        var stored = await ReloadAsync(instance.Id);
        stored.State.Should().Be(WorkloadInstanceState.Healthy, "the in-band failure unwinds Switching → the original managed-running state");
        stored.Provider.Should().Be(KubernetesProvider.Id, "ownership was NOT released — the provider stays managed");
        stored.CanMutate.Should().BeTrue("the new-mutation block is lifted once the switch unwinds");
        renderer.RenderCalls.Should().Be(1, "artifacts were rendered before the failing release step");
        audit.Entries.Should().BeEmpty("an unwound switch never audits a completed switch");
        bus.Published.Should().BeEmpty("no reconcile nudge for an unwound switch");
    }

    [Fact]
    public async Task Takeover_render_failure_unwinds_without_releasing_ownership()
    {
        var instance = SeedHealthyManaged();
        renderer.Throw = new InvalidOperationException("externalGatewayUrl not valid");

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.Failed);
        var stored = await ReloadAsync(instance.Id);
        stored.State.Should().Be(WorkloadInstanceState.Healthy);
        stored.Provider.Should().Be(KubernetesProvider.Id);
        releaser.ReleaseCalls.Should().Be(0, "ownership is never released when the takeover render fails first");
    }

    [Fact]
    public async Task Switch_is_rejected_with_409_and_the_active_intent_id_while_an_intent_is_active()
    {
        var instance = SeedHealthyManaged();
        var activeIntent = Guid.NewGuid();
        intentProvider.ActiveIntentByPlugin[instance.GroupInstanceId] = activeIntent;

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.Conflict);
        result.ActiveIntentId.Should().Be(activeIntent);

        var stored = await ReloadAsync(instance.Id);
        stored.State.Should().Be(WorkloadInstanceState.Healthy, "the switch must not mutate while an intent is active");
        stored.Provider.Should().Be(KubernetesProvider.Id);
        renderer.RenderCalls.Should().Be(0);
        releaser.ReleaseCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_switching_instance_rejects_a_new_switch_derived_from_the_state()
    {
        var instance = SeedHealthyManaged();
        instance.TransitionTo(WorkloadInstanceState.Switching, WorkloadStateReason.HealthObserved, null, Now);
        await repository.UpdateAsync(instance);

        instance.CanMutate.Should().BeFalse("a Switching instance forbids new mutations — the block is DERIVED from the state");

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.NotSwitchable);
        result.BlockingState.Should().Be(WorkloadInstanceState.Switching);
        renderer.RenderCalls.Should().Be(0);
        releaser.ReleaseCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_completed_switch_writes_one_audit_entry_attributed_to_the_actor()
    {
        var instance = SeedHealthyManaged();
        var actor = Guid.NewGuid();

        await CreateService().SwitchToManualAsync(instance.Id, actor, CancellationToken.None);

        audit.Entries.Should().ContainSingle();
        var entry = audit.Entries[0];
        entry.Action.Should().Be("workloads.provider.switched-to-manual");
        entry.EntityId.Should().Be(instance.Id);
        entry.ActorUserId.Should().Be(actor);
    }

    [Fact]
    public async Task Mid_switch_the_instance_is_exactly_switching_and_blocked_from_managed_reconcile()
    {
        var instance = SeedHealthyManaged();

        WorkloadInstanceState? observedMidSwitch = null;
        bool? canMutateMidSwitch = null;
        WorkloadInstanceState? persistedMidSwitch = null;
        releaser.OnRelease = inst =>
        {
            var fresh = repository.GetByIdAsync(inst.Id).GetAwaiter().GetResult()!;
            observedMidSwitch = fresh.State;
            canMutateMidSwitch = fresh.CanMutate;
            persistedMidSwitch = repository.Updates.Last(u => u.Id == inst.Id).State;
        };

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.Success);
        observedMidSwitch.Should().Be(WorkloadInstanceState.Switching,
            "mid-switch the ownership field is EXACTLY Switching — never both-owned nor neither-owned");
        persistedMidSwitch.Should().Be(WorkloadInstanceState.Switching, "Switching is written before ownership is released");
        canMutateMidSwitch.Should().BeFalse("a Switching instance is blocked from managed reconcile (CanMutate is the apply-gate the engine checks)");
    }

    [Fact]
    public async Task Takeover_artifacts_are_rendered_before_ownership_is_released()
    {
        var instance = SeedHealthyManaged();

        await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        callOrder.Should().Equal(new[] { "render", "release" });
    }

    [Fact]
    public async Task A_replica_that_cannot_acquire_the_switch_lock_does_not_perform_the_switch()
    {
        var instance = SeedHealthyManaged();
        lockProvider.Grant = false;

        var result = await CreateService().SwitchToManualAsync(
            instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.NotLeader);
        var stored = await ReloadAsync(instance.Id);
        stored.State.Should().Be(WorkloadInstanceState.Healthy, "no mutation on a non-leader replica");
        stored.Provider.Should().Be(KubernetesProvider.Id);
        renderer.RenderCalls.Should().Be(0);
        releaser.ReleaseCalls.Should().Be(0);
        audit.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Unknown_instance_returns_not_found()
    {
        var result = await CreateService().SwitchToManualAsync(
            Guid.NewGuid(), actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.NotFound);
        renderer.RenderCalls.Should().Be(0);
        releaser.ReleaseCalls.Should().Be(0);
    }

    private sealed class StubIntentProvider : IActiveWorkloadIntentProvider
    {
        public Dictionary<Guid, Guid> ActiveIntentByPlugin { get; } = new();

        public Task<WorkloadDesiredSpec?> TryGetActiveTargetSpecAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken)
            => Task.FromResult<WorkloadDesiredSpec?>(null);

        public Task<Guid?> GetActiveIntentIdAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
            => Task.FromResult(ActiveIntentByPlugin.TryGetValue(pluginInstanceId, out var id) ? id : (Guid?)null);
    }

    private sealed class RecordingTakeoverRenderer(List<string> order) : IWorkloadSwitchTakeoverRenderer
    {
        public int RenderCalls { get; private set; }
        public Exception? Throw { get; set; }

        public Task RenderTakeoverAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
        {
            RenderCalls++;
            order.Add("render");
            if (Throw is not null)
            {
                throw Throw;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class RecordingOwnershipReleaser(List<string> order) : IWorkloadManagedOwnershipReleaser
    {
        public int ReleaseCalls { get; private set; }
        public WorkloadProviderId? LastProvider { get; private set; }
        public Exception? Throw { get; set; }
        public Action<WorkloadInstance>? OnRelease { get; set; }

        public Task ReleaseAsync(WorkloadInstance instance, WorkloadProviderId provider, CancellationToken cancellationToken = default)
        {
            ReleaseCalls++;
            LastProvider = provider;
            order.Add("release");
            OnRelease?.Invoke(instance);
            if (Throw is not null)
            {
                throw Throw;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAuditWriter : IWorkloadAuditSink
    {
        public List<Reeve.Workloads.Abstractions.WorkloadAuditEntry> Entries { get; } = new();

        public Task WriteAsync(
            Reeve.Workloads.Abstractions.WorkloadAuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class GrantingLockProvider : IWorkloadLockProvider
    {
        public bool Grant { get; set; } = true;

        public Task<IWorkloadLock?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
            => Task.FromResult<IWorkloadLock?>(Grant ? new FakeLock() : null);

        private sealed class FakeLock : IWorkloadLock
        {
            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingInstanceRepository : IWorkloadInstanceRepository
    {
        private readonly List<WorkloadInstance> instances = new();

        public List<(Guid Id, WorkloadInstanceState State)> Updates { get; } = new();

        public Task AddAsync(WorkloadInstance instance, CancellationToken ct = default)
        {
            instances.Add(instance);
            return Task.CompletedTask;
        }

        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(instances.FirstOrDefault(i => i.Id == id));

        public Task UpdateAsync(WorkloadInstance instance, CancellationToken ct = default)
        {
            Updates.Add((instance.Id, instance.State));
            return Task.CompletedTask;
        }

        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task DeleteAsync(WorkloadInstance instance, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock, IWorkloadClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }
}
