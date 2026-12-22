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
using ReeveExpressionNamespaces = Reeve.Infrastructure.Automations.ReeveExpressionNamespaces;
using Reeve.Infrastructure.Automations.Blocks;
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
    private readonly List<WorkflowExecutionLog> rows = [];
    private readonly Workflow workflow;

    public WorkflowStartsTests()
    {
        var registered = new RegisteredWorkflowBlocks(
            [new RecordingBlock(new RecordingLedger(), idempotent: true), new AuthorizingSubWorkflowBlockFactory()]);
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
        Publish(workflow, null, Recording("a"));
        world.Journal.OpenRunAsync(Arg.Do<WorkflowExecutionLog>(rows.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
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
        thrown.Message.Should().Contain("do not start the workflow again").And.Contain("refused by the budget");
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

        (await start.Should().ThrowAsync<WorkflowStartUnansweredException>()).Which.Message
            .Should().Contain("did not start").And.Contain("may be started again");
    }

    [Fact]
    public async Task A_trigger_start_stores_everything_it_was_given()
    {
        var callee = world.Unpublished(workflow.CreatedByUserId);
        Publish(callee, null, Recording("b"));
        var root = new Workflow(
            Guid.NewGuid(), "root", null, workflow.CreatedByUserId, DateTimeOffset.UnixEpoch,
            executionTimeoutSeconds: 90,
            retryPolicyJson: """{"maxAttempts":3,"backoffStrategy":"exponential","initialDelayMs":250}""");
        Publish(root, """[{"name":"Note","type":"String","isRequired":true}]""", Recording("a"), Calling("c", callee));
        world.Store.LoadAsync(root.Id, Arg.Any<CancellationToken>()).Returns(root);
        MachineRunAdmission? stored = null;
        await store.AdmitAsync(Arg.Do<MachineRunAdmission>(run => stored = run), Arg.Any<CancellationToken>());
        var chain = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var fire = new AbstractionsFire
        {
            AutomationId = Guid.NewGuid(),
            TriggerId = Guid.NewGuid(),
            FiredAtUtc = new DateTimeOffset(2031, 5, 4, 3, 2, 1, TimeSpan.Zero),
            Payload = new Dictionary<string, object?> { ["sensor"] = "front-door" },
        };

        await StartAsync(new WorkflowStartCommand(root.Id)
        {
            Fire = fire,
            Arguments = new Dictionary<string, object?> { ["Note"] = "hello" },
            StartChain = chain,
            RecordLogEntries = true,
        });

        stored.Should().NotBeNull();
        stored!.WorkflowId.Should().Be(root.Id);
        stored.OwnerUserId.Should().Be(root.CreatedByUserId);
        stored.AutomationId.Should().Be(fire.AutomationId);
        stored.StartKind.Should().Be(WorkflowStartKind.Trigger);
        stored.TraceMode.Should().Be(WorkflowTraceMode.Full);
        stored.RecordLogEntries.Should().BeTrue();
        var pins = new[] { (root.Id, root.CurrentVersion!.Id), (callee.Id, callee.CurrentVersion!.Id) };
        stored.PinnedVersions.Select(pin => (pin.WorkflowId, pin.VersionId)).Should().BeEquivalentTo(pins);
        var image = RunImageSerializer.Deserialize(stored.Image);
        image.ExecutionId.Should().Be(stored.ExecutionId);
        image.UserId.Should().Be(root.CreatedByUserId);
        image.RootVersionId.Should().Be(root.CurrentVersion!.Id);
        image.PinnedVersions.Select(pin => (pin.WorkflowId, pin.VersionId)).Should().BeEquivalentTo(pins);
        image.Parameters["Note"].GetString().Should().Be("hello");
        image.Trigger!.Envelope.GetRawText().Should()
            .Contain(fire.TriggerId.ToString()).And.Contain("front-door").And.Contain("2031-05-04T03:02:01");
        image.StartChain.Should().Equal(chain);
        image.Run.Should().Be(new RunImageRunPolicy(90, 3, 250, RunImageBackoff.Exponential));
    }

    [Fact]
    public async Task A_node_refused_in_a_callee_leaves_one_history_row_and_stores_nothing()
    {
        var callee = world.Unpublished(workflow.CreatedByUserId);
        Publish(callee, null, Recording("b"));
        Publish(workflow, null, Calling("c", callee));
        validator.ValidateAsync(
                Arg.Is<WorkflowNodeValidationRequest>(request => request.WorkflowId == callee.Id), Arg.Any<CancellationToken>())
            .Returns([new WorkflowValidationFinding("refused", "No.")]);

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        var thrown = (await start.Should().ThrowAsync<WorkflowStartFindingsException>()).Which;
        thrown.Reason.Should().Be(WorkflowFailureReasons.NodeValidationRefused);
        thrown.WorkflowVersionId.Should().Be(callee.CurrentVersion!.Id);
        rows.Should().ContainSingle();
        await store.DidNotReceiveWithAnyArgs().AdmitAsync(default!, default);
    }

    [Fact]
    public async Task An_argument_that_is_not_a_parameter_leaves_one_history_row_and_stores_nothing()
    {
        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id)
        {
            Arguments = new Dictionary<string, object?> { ["Nope"] = 1 },
        });

        (await start.Should().ThrowAsync<WorkflowStartFindingsException>()).Which.Reason
            .Should().Be(WorkflowFailureReasons.StartArgumentsInvalid);
        rows.Should().ContainSingle();
        await store.DidNotReceiveWithAnyArgs().AdmitAsync(default!, default);
    }

    [Fact]
    public async Task A_start_that_was_already_cancelled_claims_no_fire()
    {
        var start = () => StartAsync(Fired("key"), cancellationToken: new CancellationToken(canceled: true));

        await start.Should().ThrowAsync<OperationCanceledException>();
        await grain.DidNotReceive().Open(Arg.Any<GrainFire?>());
    }

    [Fact]
    public async Task A_start_cancelled_while_the_host_is_asked_stores_nothing()
    {
        using var cancellation = new CancellationTokenSource();
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return WorkflowStartDecision.Admit;
            });

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id), cancellationToken: cancellation.Token);

        await start.Should().ThrowAsync<OperationCanceledException>();
        await store.DidNotReceiveWithAnyArgs().AdmitAsync(default!, default);
    }

    [Fact]
    public async Task A_start_cancelled_while_the_run_is_stored_is_still_admitted_and_answered()
    {
        using var cancellation = new CancellationTokenSource();
        store.AdmitAsync(Arg.Any<MachineRunAdmission>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                cancellation.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        var result = await StartAsync(new WorkflowStartCommand(workflow.Id), cancellationToken: cancellation.Token);

        var id = result.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;
        await grain.Received(1).Admit(id);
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

    private static GraphStep Recording(string id) => new(id, "recording");

    private static GraphStep Calling(string id, Workflow callee) => new(id, "SubWorkflow")
    {
        Config = new Dictionary<string, object?> { ["WorkflowId"] = callee.Id.ToString() },
    };

    private void Publish(Workflow target, string? parameters, params GraphStep[] steps)
    {
        var version = new WorkflowVersion(
            Guid.NewGuid(), target.Id, 1, MachineGraphs.Chain(steps).ToJson(), parameters, null,
            target.CreatedByUserId, DateTimeOffset.UnixEpoch);
        target.SetCurrentVersion(version, DateTimeOffset.UnixEpoch);
        world.Store.LoadVersionAsync(version.Id, Arg.Any<CancellationToken>()).Returns(version);
    }

    private static WorkflowStartCommand Fired(Guid workflowId, string key) =>
        new(workflowId) { Fire = new AbstractionsFire { DedupKey = key } };

    private WorkflowStartCommand Fired(string key) => Fired(workflow.Id, key);

    private Task<WorkflowStartResult> StartAsync(
        WorkflowStartCommand command, IBackendCluster? through = null, CancellationToken cancellationToken = default)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var options = new WorkflowOptions();
        options.Engine.FireDedupWindowSeconds = 7;
        options.TraceMode = WorkflowTraceMode.Full;
        var compilation = new CompilationOptions
        {
            NamespaceRegistrations = ReeveExpressionNamespaces.All,
            HelperResolver = NullHelperResolver.Instance,
        };
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns(Replica);
        var executorOptions = new WorkflowGraphExecutorOptions { TimeProvider = time };
        var guards = new WorkflowStartGuards(admission, validator, blocks, NullLogger<WorkflowStartGuards>.Instance);
        var recorder = new WorkflowStartRefusalRecorder(time, NullLogger<WorkflowStartRefusalRecorder>.Instance);
        var compiler = new WorkflowStartCompiler(
            new WorkflowPrograms(new WorkflowCompilationService(
                blocks, scopes, compilation, NullLogger<WorkflowCompilationService>.Instance)),
            recorder);
        var runner = new MachineLeafRunner(
            blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, executorOptions, TimeSpan.FromSeconds(5),
            compilation: compilation);
        var admitter = new WorkflowStartAdmitter(
            guards, recorder, runner, blocks, executorOptions, store, Options.Create(options), time,
            NullLogger<WorkflowStartAdmitter>.Instance);
        var starts = new WorkflowStarts(
            through ?? cluster, replica, Options.Create(options), scopes, guards, compiler, admitter,
            NullLogger<WorkflowStarts>.Instance);
        scopes.ClearReceivedCalls();
        return starts.StartAsync(command, cancellationToken);
    }
}
