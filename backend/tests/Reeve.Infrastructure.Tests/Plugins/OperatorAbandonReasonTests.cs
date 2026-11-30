using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core.Update;
using Xunit;
using Reading = Reeve.Infrastructure.Plugins.ActivePluginUpdates.IntentReading;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class OperatorAbandonReasonTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_reason_the_workload_library_gives_an_abandon_is_one_the_sweep_reads_as_the_operators_decision()
    {
        var intent = WorkloadUpdateIntent.Create(Guid.NewGuid(), Guid.NewGuid(), "6.1.0", "6.2.0", Now);
        var intents = Substitute.For<IWorkloadUpdateIntentRepository>();
        intents.GetByIdAsync(intent.Id, Arg.Any<CancellationToken>()).Returns(intent);
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(Now);
        var service = new WorkloadUpdateAbandonService(
            intents, Substitute.For<IWorkloadUpdateReconcileNudge>(), Substitute.For<IWorkloadAuditSink>(), clock,
            Pipeline<WorkloadUpdateStageContext>.Resolve([new CommitStage()]), NullLogger<WorkloadUpdateAbandonService>.Instance,
            Substitute.For<IWorkloadGroupRepository>(), Substitute.For<IWorkloadInstanceRepository>());

        var result = await service.AbandonAsync(intent.Id, Guid.NewGuid());

        result.Status.Should().Be(WorkloadUpdateAbandonStatus.Abandoned);
        intent.Error.Should().NotBeNullOrEmpty();
        var rolledBack = new Reading(intent.Id, WorkloadUpdateOutcome.RolledBack, intent.Error, Now, "6.1.0", "6.2.0");
        ActivePluginUpdates.Classify(rolledBack).Should().Be(PluginUpdateOutcomeState.Abandoned);
    }

    private sealed class CommitStage : IStage<WorkloadUpdateStageContext>
    {
        public string Id => WorkloadUpdateStages.CommitVersion;

        public StagePlacement Placement => StagePlacement.First;

        public StageReversibility Reversibility => StageReversibility.Reversible;

        public StageBudget Budget => StageBudget.None;

        public ValueTask<StageOutcome> UpAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(StageOutcome.Done);

        public ValueTask<StageOutcome> DownAsync(WorkloadUpdateStageContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(StageOutcome.Done);
    }
}
