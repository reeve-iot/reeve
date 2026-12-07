using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions.Update;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class SwitchBootRecoveryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 7, 12, 9, 0, 0, TimeSpan.Zero);
    private const string PluginTypeId = "acme.zwave";
    private const string WorkloadId = "controller";

    [Fact]
    public async Task Stranded_Switching_instance_is_unwound_to_a_managed_running_state_with_the_block_lifted()
    {
        var instance = SeedSwitching();
        var instanceRepo = new FakeInstanceRepo(instance);
        var resumer = NewResumer(new FakeIntentRepo(), instanceRepo);

        await resumer.ResumeOpenIntentsAsync(CancellationToken.None);

        instance.State.Should().NotBe(WorkloadInstanceState.Switching, "the mid-switch instance is unwound off Switching");
        instance.State.Should().BeOneOf(
            new[] { WorkloadInstanceState.Healthy, WorkloadInstanceState.Degraded },
            "recovery transitions Switching → a managed-running state (re-derived at the next resync)");
        instance.CanMutate.Should().BeTrue(
            "leaving Switching lifts the switch block (CanMutate is derived from the single ownership field) so managed reconcile/auto-updates resume");
        instance.Provider.Should().Be(KubernetesProvider.Id, "the unwind never touches the managed provider");
        instanceRepo.Updated.Should().Contain(instance.Id, "the unwind is persisted");
    }

    [Fact]
    public async Task Stranded_Switching_is_recovered_to_Degraded_HealthLost_pending_the_next_resync()
    {
        var instance = SeedSwitching();
        var instanceRepo = new FakeInstanceRepo(instance);
        var resumer = NewResumer(new FakeIntentRepo(), instanceRepo);

        await resumer.ResumeOpenIntentsAsync(CancellationToken.None);

        instance.State.Should().Be(WorkloadInstanceState.Degraded);
        instance.StateReason.Should().Be(WorkloadStateReason.HealthLost);
    }

    [Fact]
    public async Task Instance_already_ExternallyManaged_at_boot_is_a_no_op_and_is_never_re_owned()
    {
        var disowned = SeedExternallyManaged();
        var instanceRepo = new FakeInstanceRepo(disowned);
        var resumer = NewResumer(new FakeIntentRepo(), instanceRepo);

        await resumer.ResumeOpenIntentsAsync(CancellationToken.None);

        disowned.State.Should().Be(WorkloadInstanceState.ExternallyManaged, "an already-disowned instance is never re-owned (double-owner window)");
        disowned.Provider.Should().Be(ManualProvider.Id, "the ownership field is preserved — recovery does not flip it back to a managed provider");
        instanceRepo.Updated.Should().NotContain(disowned.Id, "recovery does not mutate an ExternallyManaged instance at all");
    }

    [Fact]
    public async Task A_Switching_instance_is_unwound_while_an_ExternallyManaged_one_is_left_untouched_in_the_same_pass()
    {
        var stranded = SeedSwitching();
        var disowned = SeedExternallyManaged();
        var instanceRepo = new FakeInstanceRepo(stranded, disowned);
        var resumer = NewResumer(new FakeIntentRepo(), instanceRepo);

        await resumer.ResumeOpenIntentsAsync(CancellationToken.None);

        stranded.State.Should().Be(WorkloadInstanceState.Degraded, "the mid-switch instance is unwound");
        disowned.State.Should().Be(WorkloadInstanceState.ExternallyManaged, "the disowned instance is left exactly where it is");
        disowned.Provider.Should().Be(ManualProvider.Id);
        instanceRepo.Updated.Should().Contain(stranded.Id).And.NotContain(disowned.Id);
    }

    [Fact]
    public async Task Open_intent_on_an_ExternallyManaged_instance_is_terminalized_not_resumed()
    {
        var disowned = SeedExternallyManaged(manualProvider: false);
        var intent = ResumableIntentAtTheGate(disowned.GroupInstanceId);
        var intentRepo = new FakeIntentRepo(intent);
        var resumer = NewResumer(intentRepo, new FakeInstanceRepo(disowned));

        await resumer.ResumeOpenIntentsAsync(CancellationToken.None);

        intent.IsTerminal.Should().BeTrue("a stale intent on a disowned instance must go terminal so the filtered unique index cannot wedge");
        intent.Outcome.Should().Be(WorkloadUpdateOutcome.RollbackFailed);
        intent.Error.Should().NotBeNullOrWhiteSpace();
        intentRepo.Updated.Should().Contain(intent, "the terminalization is persisted");
    }

    [Fact]
    public async Task Open_intent_on_a_still_managed_instance_is_left_active_and_resumed_normally()
    {
        var managed = SeedHealthyManaged();
        var intent = ResumableIntentAtTheGate(managed.GroupInstanceId);
        var intentRepo = new FakeIntentRepo(intent);
        var resumer = NewResumer(intentRepo, new FakeInstanceRepo(managed));

        await resumer.ResumeOpenIntentsAsync(CancellationToken.None);

        intent.CurrentStage.Should().Be(WorkloadUpdateStages.HealthGate, "a resumable intent on a managed instance is left in place");
        intent.IsActive.Should().BeTrue();
        intentRepo.Updated.Should().NotContain(intent);
    }

    [Fact]
    public async Task Nothing_stranded_and_no_disowned_intents_is_a_no_op()
    {
        var managed = SeedHealthyManaged();
        var instanceRepo = new FakeInstanceRepo(managed);
        var resumer = NewResumer(new FakeIntentRepo(), instanceRepo);

        var act = () => resumer.ResumeOpenIntentsAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        instanceRepo.Updated.Should().BeEmpty("a healthy managed instance with no open intents needs no recovery");
    }

    private static WorkloadIntentResumer NewResumer(FakeIntentRepo intentRepo, FakeInstanceRepo instanceRepo)
        => new(intentRepo, new FixedClock(T0.AddMinutes(16)), NullLogger<WorkloadIntentResumer>.Instance, instanceRepo, Substitute.For<IWorkloadGroupRepository>(), NewRegistry());

    private static IWorkloadProviderRegistry NewRegistry()
    {
        var registry = Substitute.For<IWorkloadProviderRegistry>();
        registry.Describe(Arg.Any<WorkloadProviderId>())
            .Returns(call => ShippedWorkloadProviders.Describe(call.Arg<WorkloadProviderId>()));
        return registry;
    }

    private static WorkloadInstance SeedHealthyManaged()
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), PluginTypeId, WorkloadId, T0);
        instance.SetProvider(KubernetesProvider.Id, T0);
        instance.SetAppliedSpecHash("sha256:applied", T0);
        instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, T0);
        instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, T0);
        return instance;
    }

    private static WorkloadInstance SeedSwitching()
    {
        var instance = SeedHealthyManaged();
        instance.TransitionTo(WorkloadInstanceState.Switching, WorkloadStateReason.HealthObserved,
            "Managed→manual provider switch in progress.", T0);
        return instance;
    }

    private static WorkloadInstance SeedExternallyManaged(bool manualProvider = true)
    {
        var instance = SeedSwitching();
        if (manualProvider)
        {
            instance.SetProvider(ManualProvider.Id, T0);
        }

        instance.TransitionTo(WorkloadInstanceState.ExternallyManaged, WorkloadStateReason.ExternalHealthObserved,
            "Switched to the manual provider.", T0);
        return instance;
    }

    private static WorkloadUpdateIntent ResumableIntentAtTheGate(Guid pluginInstanceId)
    {
        var intent = WorkloadUpdateIntent.Create(Guid.NewGuid(), pluginInstanceId, "1.0.0", "1.1.0", T0);
        intent.StageSnapshots(
            new WorkloadUpdateSnapshots { TargetSpecs = SpecMap(), PreviousSpecs = SpecMap() }, T0);
        intent.RecordStageJournal(new PipelineJournal(
            [
                new StageEntry(WorkloadUpdateStages.Params, T0, PipelineDirection.Forward, StageEntryState.Done, null),
                new StageEntry(WorkloadUpdateStages.Sidecar, T0, PipelineDirection.Forward, StageEntryState.Done, null),
                new StageEntry(WorkloadUpdateStages.HealthGate, T0, PipelineDirection.Forward, StageEntryState.Working, null),
            ],
            PipelineDirection.Forward,
            PipelineState.Running));
        return intent;
    }

    private static IReadOnlyDictionary<string, WorkloadDesiredSpec> SpecMap() =>
        new Dictionary<string, WorkloadDesiredSpec>(StringComparer.Ordinal) { ["gateway"] = Spec("gateway") };

    private static WorkloadDesiredSpec Spec(string workloadId) => new()
    {
        GroupInstanceId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
        GroupId = "acme.thread",
        WorkloadId = workloadId,
        InstanceId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
        Inst8 = "bbbbbbbb",
        Provider = KubernetesProvider.Id,
        ResourceName = $"reeve-{workloadId}",
        SecretName = $"reeve-{workloadId}-secret",
        Labels = new Dictionary<string, string>(),
        Image = "registry.example.com/acme/thread@sha256:deadbeef",
        Kind = WorkloadKind.Service,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
        SpecHash = "hash-" + workloadId,
    };

    private sealed class FakeInstanceRepo(params WorkloadInstance[] instances) : IWorkloadInstanceRepository
    {
        private readonly List<WorkloadInstance> _instances = instances.ToList();
        public List<Guid> Updated { get; } = new();

        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(_instances.Where(i => i.State == state).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(_instances.Where(i => i.GroupInstanceId == pluginInstanceId).ToList());

        public Task UpdateAsync(WorkloadInstance instance, CancellationToken ct = default)
        {
            Updated.Add(instance.Id);
            return Task.CompletedTask;
        }

        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(_instances.FirstOrDefault(i => i.Id == id));

        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task AddAsync(WorkloadInstance instance, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task DeleteAsync(WorkloadInstance instance, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeIntentRepo(params WorkloadUpdateIntent[] open) : IWorkloadUpdateIntentRepository
    {
        private readonly List<WorkloadUpdateIntent> _open = open.ToList();
        public List<WorkloadUpdateIntent> Updated { get; } = new();

        public Task<IReadOnlyList<WorkloadUpdateIntent>> GetOpenIntentsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WorkloadUpdateIntent>>(_open.Where(i => i.IsActive).ToList());

        public Task UpdateAsync(WorkloadUpdateIntent intent, CancellationToken ct = default)
        {
            Updated.Add(intent);
            return Task.CompletedTask;
        }

        public Task<WorkloadUpdateIntent?> GetActiveForInstanceAsync(Guid pluginInstanceId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<Guid?> GetActiveIntentIdAsync(Guid pluginInstanceId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<WorkloadUpdateIntent?> GetLatestForInstanceAsync(Guid pluginInstanceId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<WorkloadUpdateIntent?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkloadUpdateIntent>> GetRecentForInstanceAsync(Guid pluginInstanceId, int limit, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task AddAsync(WorkloadUpdateIntent intent, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock, IWorkloadClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }
}
