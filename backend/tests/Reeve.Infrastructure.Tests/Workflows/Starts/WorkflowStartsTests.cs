#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orleans;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using AbstractionsFire = ReeveWorkflow.Abstractions.WorkflowFire;
using GrainFire = Reeve.Infrastructure.Workflows.Grains.WorkflowFire;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowStartsTests
{
    private const string Replica = "replica-a";

    private readonly StartScope world = new();
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IGrainFactory grains = Substitute.For<IGrainFactory>();
    private readonly IWorkflowGrain grain = Substitute.For<IWorkflowGrain>();
    private readonly IWorkflowRunScopeFactory scopes = Substitute.For<IWorkflowRunScopeFactory>();
    private readonly IWorkflowStartAdmission admission = Substitute.For<IWorkflowStartAdmission>();
    private readonly IWorkflowNodeValidator validator = Substitute.For<IWorkflowNodeValidator>();
    private readonly IWorkflowBlocks blocks = Substitute.For<IWorkflowBlocks>();
    private readonly IMachineRunStore store = Substitute.For<IMachineRunStore>();
    private readonly Workflow workflow;

    public WorkflowStartsTests()
    {
        var registered = new RegisteredWorkflowBlocks([new RecordingBlock(new RecordingLedger(), idempotent: true)]);
        blocks.Find(Arg.Any<string>()).Returns(call => registered.Find(call.Arg<string>()));
        blocks.GetAll().Returns(registered.GetAll());
        blocks.Generation.Returns(((IWorkflowBlocks)registered).Generation);
        cluster.Grains.Returns(grains);
        grains.GetGrain<IWorkflowGrain>(Arg.Any<Guid>()).Returns(grain);
        grain.Open(Arg.Any<GrainFire?>()).Returns(WorkflowStartOpening.Opened);
        grain.Admit(Arg.Any<Guid>()).Returns(new WorkflowStartAnswer.Started());
        scopes.CreateScope().Returns(world.Scope);
        world.Scope.Services.Returns(Substitute.For<IServiceProvider>());
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkflowStartDecision.Admit);
        validator.ValidateAsync(Arg.Any<WorkflowNodeValidationRequest>(), Arg.Any<CancellationToken>()).Returns([]);
        workflow = world.Unpublished(Guid.NewGuid());
        workflow.SetCurrentVersion(
            new WorkflowVersion(
                Guid.NewGuid(), workflow.Id, 1, MachineGraphs.Chain(new GraphStep("a", "recording")).ToJson(), null, null,
                workflow.CreatedByUserId, DateTimeOffset.UnixEpoch),
            DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public async Task A_fire_the_workflow_already_has_reads_nothing()
    {
        grain.Open(Arg.Any<GrainFire?>()).Returns(WorkflowStartOpening.DuplicateFire);

        var result = await StartAsync(Fired("key"));

        result.Should().Be(new WorkflowStartResult.NotStarted("dropped", "fire_dedup"));
        scopes.DidNotReceive().CreateScope();
        await grain.DidNotReceive().Admit(Arg.Any<Guid>());
    }

    [Fact]
    public async Task A_start_the_host_refuses_compiles_and_stores_nothing()
    {
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkflowStartDecision.Refuse("workflow-disabled", "Switched off."));

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        (await start.Should().ThrowAsync<WorkflowStartRefusedException>()).Which.Code.Should().Be("workflow-disabled");
        blocks.DidNotReceive().Find(Arg.Any<string>());
        await store.DidNotReceiveWithAnyArgs().AdmitAsync(default!, default);
    }

    [Fact]
    public async Task A_start_past_the_call_depth_reads_nothing()
    {
        var chain = Enumerable.Range(0, WorkflowRunAdmission.MaxWorkflowCallDepth + 1).Select(_ => Guid.NewGuid()).ToList();

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id) { StartChain = chain });

        await start.Should().ThrowAsync<WorkflowCallDepthExceededException>();
        scopes.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task A_fire_without_a_key_is_opened_without_one()
    {
        await StartAsync(new WorkflowStartCommand(workflow.Id) { Fire = new AbstractionsFire() });

        await grain.Received(1).Open(null);
    }

    [Theory]
    [InlineData("state:sensor|obs:1", null)]
    [InlineData(FireDedupKey.PayloadNamed + "state:sensor", Replica)]
    public async Task A_fire_is_opened_with_the_window_and_the_holder_of_its_key(string key, string? holder)
    {
        await StartAsync(Fired(key));

        await grain.Received(1).Open(new GrainFire(key, TimeSpan.FromSeconds(7), holder));
    }

    [Fact]
    public async Task A_replica_without_a_silo_claims_and_reads_nothing()
    {
        var safeMode = Substitute.For<ISafeModeState>();
        safeMode.IsActive.Returns(true);
        var gate = new BackendClusterGate(safeMode);

        var start = () => StartAsync(Fired("key"), gate);

        await start.Should().ThrowAsync<WorkflowHostStartingException>();
        scopes.DidNotReceive().CreateScope();
        await grain.DidNotReceive().Open(Arg.Any<GrainFire?>());
    }

    [Fact]
    public async Task A_stored_run_whose_admission_throws_is_reported_as_unanswered()
    {
        var fault = new TimeoutException();
        grain.Admit(Arg.Any<Guid>()).ThrowsAsync(fault);

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        var thrown = (await start.Should().ThrowAsync<WorkflowStartUnansweredException>()).Which;
        thrown.WorkflowId.Should().Be(workflow.Id);
        thrown.InnerException.Should().BeSameAs(fault);
        await grain.Received(1).Admit(thrown.ExecutionId);
        await store.Received(1).AdmitAsync(
            Arg.Is<MachineRunAdmission>(run => run.ExecutionId == thrown.ExecutionId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stored_run_the_workflow_does_not_find_is_reported_as_unanswered()
    {
        grain.Admit(Arg.Any<Guid>()).Returns(new WorkflowStartAnswer.Missing());

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        await start.Should().ThrowAsync<WorkflowStartUnansweredException>();
    }

    [Fact]
    public async Task An_overflow_the_workflow_rejects_is_a_concurrency_refusal()
    {
        grain.Admit(Arg.Any<Guid>()).Returns(new WorkflowStartAnswer.Refused("errored", "queue_full"));

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        var thrown = (await start.Should().ThrowAsync<WorkflowConcurrencyException>()).Which;
        thrown.Mode.Should().Be(workflow.Mode.ToString());
        thrown.Message.Should().Contain("queue_full").And.Contain("OverflowBehavior");
    }

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task Every_answer_of_the_workflow_reaches_the_caller(string answer)
    {
        grain.Admit(Arg.Any<Guid>()).Returns(AnswerNamed(answer));

        var result = await StartAsync(new WorkflowStartCommand(workflow.Id));

        var id = () => (Guid)grain.ReceivedCalls().Last().GetArguments()[0]!;
        result.Should().Be(answer switch
        {
            "started" => new WorkflowStartResult.Started(id()),
            "queued" => new WorkflowStartResult.Queued(id()),
            "restart-pending" => new WorkflowStartResult.RestartPending(id()),
            "cancelled" => new WorkflowStartResult.Cancelled(id()),
            _ => new WorkflowStartResult.NotStarted("skipped", "busy"),
        });
    }

    public static TheoryData<string> Answers => ["started", "queued", "restart-pending", "cancelled", "skipped"];

    private static WorkflowStartAnswer AnswerNamed(string answer) => answer switch
    {
        "started" => new WorkflowStartAnswer.Started(),
        "queued" => new WorkflowStartAnswer.Queued(),
        "restart-pending" => new WorkflowStartAnswer.RestartPending(),
        "cancelled" => new WorkflowStartAnswer.Cancelled(),
        _ => new WorkflowStartAnswer.Refused("skipped", "busy"),
    };

    private static WorkflowStartCommand Fired(Guid workflowId, string key) =>
        new(workflowId) { Fire = new AbstractionsFire { DedupKey = key } };

    private WorkflowStartCommand Fired(string key) => Fired(workflow.Id, key);

    private Task<WorkflowStartResult> StartAsync(WorkflowStartCommand command, IBackendCluster? through = null)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var options = new WorkflowOptions();
        options.Engine.FireDedupWindowSeconds = 7;
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns(Replica);
        var executorOptions = new WorkflowGraphExecutorOptions { TimeProvider = time };
        var guards = new WorkflowStartGuards(admission, validator, blocks, NullLogger<WorkflowStartGuards>.Instance);
        var recorder = new WorkflowStartRefusalRecorder(time, NullLogger<WorkflowStartRefusalRecorder>.Instance);
        var compiler = new WorkflowStartCompiler(
            new WorkflowPrograms(new WorkflowCompilationService(
                blocks, scopes, null, NullLogger<WorkflowCompilationService>.Instance)),
            recorder);
        var runner = new MachineLeafRunner(
            blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, executorOptions, TimeSpan.FromSeconds(5));
        var admitter = new WorkflowStartAdmitter(
            guards, recorder, runner, blocks, executorOptions, store, Options.Create(options), time,
            NullLogger<WorkflowStartAdmitter>.Instance);
        var starts = new WorkflowStarts(
            through ?? cluster, replica, Options.Create(options), scopes, guards, compiler, admitter,
            NullLogger<WorkflowStarts>.Instance);
        scopes.ClearReceivedCalls();
        return starts.StartAsync(command, CancellationToken.None);
    }
}
