using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orleans;
using Reeve.Application.Workflows;
using ReeveExpressionNamespaces = Reeve.Infrastructure.Automations.ReeveExpressionNamespaces;
using Reeve.Infrastructure.Automations.Blocks;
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

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowStartsTests
{
    private readonly StartScope world = new();
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IGrainFactory grains = Substitute.For<IGrainFactory>();
    private readonly IWorkflowGrain grain = Substitute.For<IWorkflowGrain>();
    private readonly IWorkflowRunScopeFactory scopes = Substitute.For<IWorkflowRunScopeFactory>();
    private readonly IWorkflowStartAdmission admission = Substitute.For<IWorkflowStartAdmission>();
    private readonly IWorkflowNodeValidator validator = Substitute.For<IWorkflowNodeValidator>();
    private readonly IWorkflowBlocks blocks = Substitute.For<IWorkflowBlocks>();
    private readonly List<WorkflowRunStart> sent = [];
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
        grain.Start(Arg.Do<WorkflowRunStart>(sent.Add)).Returns(new WorkflowStartAnswer.Started());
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
    public async Task A_start_the_host_refuses_compiles_and_stores_nothing()
    {
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkflowStartDecision.Refuse("workflow-disabled", "Switched off."));

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        (await start.Should().ThrowAsync<WorkflowStartRefusedException>()).Which.Code.Should().Be("workflow-disabled");
        blocks.DidNotReceive().Find(Arg.Any<string>());
        sent.Should().BeEmpty();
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
    public async Task A_replica_without_a_silo_reads_and_starts_nothing()
    {
        var gate = new BackendClusterGate();

        var start = () => StartAsync(Fired("key"), gate);

        await start.Should().ThrowAsync<WorkflowHostStartingException>();
        scopes.DidNotReceive().CreateScope();
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_the_workflow_gives_no_answer_to_is_reported_as_unknown()
    {
        var fault = new TimeoutException();
        grain.Start(Arg.Any<WorkflowRunStart>()).ThrowsAsync(fault);

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        var thrown = (await start.Should().ThrowAsync<WorkflowStartUnansweredException>()).Which;
        thrown.Kind.Should().Be(WorkflowStartUnansweredKind.Undecided);
        thrown.WorkflowId.Should().Be(workflow.Id);
        thrown.InnerException.Should().BeSameAs(fault);
        sent.Should().ContainSingle().Which.ExecutionId.Should().Be(thrown.ExecutionId);
    }

    [Fact]
    public async Task A_run_that_could_not_be_stored_is_reported_as_one_that_may_be_started_again()
    {
        grain.Start(Arg.Any<WorkflowRunStart>()).Returns(new WorkflowStartAnswer.NotStored());

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        (await start.Should().ThrowAsync<WorkflowStartUnansweredException>()).Which.Kind
            .Should().Be(WorkflowStartUnansweredKind.NotStored);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_run_of_a_debug_session_is_marked_and_takes_its_id(bool debugged)
    {
        Guid? session = debugged ? Guid.NewGuid() : null;

        await StartAsync(new WorkflowStartCommand(workflow.Id) { DebugSessionId = session });

        var start = sent.Should().ContainSingle().Subject;
        start.Debugged.Should().Be(debugged);
        (start.ExecutionId == session).Should().Be(debugged);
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

        grains.Received().GetGrain<IWorkflowGrain>(root.Id);
        var stored = sent.Should().ContainSingle().Subject;
        stored.OwnerUserId.Should().Be(root.CreatedByUserId);
        stored.AutomationId.Should().Be(fire.AutomationId);
        stored.StartKind.Should().Be(WorkflowStartKind.Trigger);
        stored.TraceMode.Should().Be(WorkflowTraceMode.Full);
        stored.RecordLogEntries.Should().BeTrue();
        var pins = new[] { (root.Id, root.CurrentVersion!.Id), (callee.Id, callee.CurrentVersion!.Id) };
        stored.Pins.Select(pin => (pin.WorkflowId, pin.VersionId)).Should().BeEquivalentTo(pins);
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
        sent.Should().BeEmpty();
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
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_that_was_already_cancelled_claims_no_fire()
    {
        var start = () => StartAsync(Fired("key"), cancellationToken: new CancellationToken(canceled: true));

        await start.Should().ThrowAsync<OperationCanceledException>();
        sent.Should().BeEmpty();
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
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_overflow_the_workflow_rejects_is_a_concurrency_refusal()
    {
        grain.Start(Arg.Any<WorkflowRunStart>()).Returns(new WorkflowStartAnswer.Refused("errored", "queue_full"));

        var start = () => StartAsync(new WorkflowStartCommand(workflow.Id));

        var thrown = (await start.Should().ThrowAsync<WorkflowConcurrencyException>()).Which;
        thrown.Mode.Should().Be(workflow.Mode.ToString());
        thrown.Message.Should().Contain("queue_full").And.Contain("OverflowBehavior");
    }

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task Every_answer_of_the_workflow_reaches_the_caller(string answer)
    {
        grain.Start(Arg.Any<WorkflowRunStart>()).Returns(AnswerNamed(answer));

        var result = await StartAsync(new WorkflowStartCommand(workflow.Id));

        var id = () => sent.Should().ContainSingle().Subject.ExecutionId;
        result.Should().Be(answer switch
        {
            "started" => new WorkflowStartResult.Started(id()),
            "queued" => new WorkflowStartResult.Queued(id()),
            "restart-pending" => new WorkflowStartResult.RestartPending(id()),
            _ => new WorkflowStartResult.NotStarted("skipped", "busy"),
        });
    }

    public static TheoryData<string> Answers => ["started", "queued", "restart-pending", "skipped"];

    private static WorkflowStartAnswer AnswerNamed(string answer) => answer switch
    {
        "started" => new WorkflowStartAnswer.Started(),
        "queued" => new WorkflowStartAnswer.Queued(),
        "restart-pending" => new WorkflowStartAnswer.RestartPending(),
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
        options.TraceMode = WorkflowTraceMode.Full;
        var compilation = new CompilationOptions
        {
            NamespaceRegistrations = ReeveExpressionNamespaces.All,
            HelperResolver = NullHelperResolver.Instance,
        };
        var executorOptions = new WorkflowGraphExecutorOptions { TimeProvider = time };
        var guards = new WorkflowStartGuards(admission, validator, blocks, NullLogger<WorkflowStartGuards>.Instance);
        var recorder = new WorkflowStartRefusalRecorder(time, NullLogger<WorkflowStartRefusalRecorder>.Instance);
        var compiler = new WorkflowStartCompiler(
            new WorkflowPrograms(new WorkflowCompilationService(
                blocks, scopes, compilation, NullLogger<WorkflowCompilationService>.Instance)),
            recorder);
        var runner = new MachineLeafRunner(
            blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, executorOptions, TimeSpan.FromSeconds(5), sandbox: null,
            compilation: compilation);
        var admitter = new WorkflowStartAdmitter(
            guards, recorder, runner, blocks, executorOptions, Options.Create(options), time,
            NullLogger<WorkflowStartAdmitter>.Instance);
        var starts = new WorkflowStarts(
            through ?? cluster, scopes, guards, compiler, admitter,
            NullLogger<WorkflowStarts>.Instance);
        scopes.ClearReceivedCalls();
        return starts.StartAsync(command, cancellationToken);
    }
}
