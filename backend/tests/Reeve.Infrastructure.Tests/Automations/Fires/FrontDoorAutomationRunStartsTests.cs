using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Fires;

public sealed class FrontDoorAutomationRunStartsTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Occurred = DateTimeOffset.Parse("2026-09-10T07:00:00Z");

    private readonly IWorkflowStarts _starts = Substitute.For<IWorkflowStarts>();
    private readonly StartRefusals.RecordingLogger<FrontDoorAutomationRunStarts> _log = new();
    private readonly ServiceProvider _services =
        new ServiceCollection().AddWorkflowContextOver(Guid.NewGuid().ToString()).BuildServiceProvider();
    private readonly Guid _run = Guid.NewGuid();
    private readonly FrontDoorAutomationRunStarts _sut;

    public FrontDoorAutomationRunStartsTests()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Occurred);
        _sut = new FrontDoorAutomationRunStarts(
            _starts,
            new DroppedPayloadKeyNotes(
                _services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<DroppedPayloadKeyNotes>.Instance),
            _log);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task The_start_carries_the_fire_the_inputs_and_the_record_of_log_entries()
    {
        WorkflowStartCommand? made = null;
        _starts.StartAsync(Arg.Do<WorkflowStartCommand>(command => made = command), Arg.Any<CancellationToken>())
            .Returns(new WorkflowStartResult.Started(_run));
        var start = Start() with
        {
            Payload = new Dictionary<string, object?> { ["zone"] = "porch" },
            InputParametersJson = """{"Room":"hall"}""",
            RecordLogEntries = true,
        };

        await _sut.StartAsync(start, CancellationToken.None);

        made!.Fire!.AutomationId.Should().Be(start.AutomationId);
        made.Fire.TriggerId.Should().Be(start.TriggerId);
        made.Fire.FiredAtUtc.Should().Be(Occurred);
        made.Fire.Payload.Should().Equal(start.Payload);
        made.Arguments["Room"]!.ToString().Should().Be("hall");
        made.RecordLogEntries.Should().BeTrue();
    }

    public static TheoryData<string, AutomationFireResult> Answers => new()
    {
        { "started", AutomationFireResult.Started },
        { "queued", AutomationFireResult.Queued },
        { "restart", AutomationFireResult.Queued },
        { "cancelled", AutomationFireResult.NotStarted },
        { "not_started", AutomationFireResult.NotStarted },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task The_answer_follows_what_the_workflow_did(string answer, AutomationFireResult expected)
    {
        Answer(answer switch
        {
            "started" => new WorkflowStartResult.Started(_run),
            "queued" => new WorkflowStartResult.Queued(_run),
            "restart" => new WorkflowStartResult.RestartPending(_run),
            "cancelled" => new WorkflowStartResult.Cancelled(_run),
            _ => new WorkflowStartResult.NotStarted("skipped", "single_mode_already_running"),
        });

        (await _sut.StartAsync(Start(), CancellationToken.None)).Should().Be(expected);
    }

    [Fact]
    public async Task A_start_that_is_not_admitted_is_said_once_until_one_is_admitted()
    {
        var start = Start();
        Answer(new WorkflowStartResult.NotStarted("skipped", "single_mode_already_running"));
        await _sut.StartAsync(start, CancellationToken.None);
        await _sut.StartAsync(start, CancellationToken.None);

        _log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("single_mode_already_running");

        Answer(new WorkflowStartResult.Started(_run));
        await _sut.StartAsync(start, CancellationToken.None);
        Answer(new WorkflowStartResult.NotStarted("skipped", "single_mode_already_running"));
        await _sut.StartAsync(start, CancellationToken.None);

        _log.At(LogLevel.Warning).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_refused_start_is_answered_as_not_started_and_logged_once()
    {
        var start = Start();
        Fail(StartRefusals.HostRefused(start.WorkflowId));

        (await _sut.StartAsync(start, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);
        (await _sut.StartAsync(start, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);

        _log.At(LogLevel.Warning).Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_that_could_not_be_answered_reaches_the_caller()
    {
        var start = Start();
        var fault = StartRefusals.AdmissionFault(start.WorkflowId);
        Fail(fault);

        var act = () => _sut.StartAsync(start, CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task A_run_that_is_stored_but_undecided_counts_as_queued_and_is_logged_with_its_trigger()
    {
        var start = Start();
        Fail(WorkflowStartUnansweredException.AdmitFailed(start.WorkflowId, _run, new TimeoutException()));

        (await _sut.StartAsync(start, CancellationToken.None)).Should().Be(AutomationFireResult.Queued);

        _log.At(LogLevel.Warning).Should().ContainSingle().Which.Should()
            .Contain(start.WorkflowId.ToString()).And.Contain(_run.ToString()).And.Contain(start.TriggerId.ToString());
    }

    [Fact]
    public async Task A_run_the_workflow_no_longer_holds_reaches_the_caller()
    {
        var start = Start();
        Fail(WorkflowStartUnansweredException.RunGone(start.WorkflowId, _run));

        var act = () => _sut.StartAsync(start, CancellationToken.None);

        await act.Should().ThrowAsync<WorkflowStartUnansweredException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_started_run_is_told_the_payload_keys_it_did_not_get(bool started)
    {
        Answer(started ? new WorkflowStartResult.Started(_run) : new WorkflowStartResult.Queued(_run));

        await _sut.StartAsync(Start() with { DroppedKeys = "image (too large)" }, CancellationToken.None);

        await using var scope = _services.CreateAsyncScope();
        var notes = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogEntries.ToListAsync();
        if (started)
        {
            var note = notes.Should().ContainSingle().Subject;
            note.ExecutionLogId.Should().Be(_run);
            note.Message.Should().Contain("image (too large)");
        }
        else
        {
            notes.Should().BeEmpty();
        }
    }

    private void Answer(WorkflowStartResult result) =>
        _starts.StartAsync(Arg.Any<WorkflowStartCommand>(), Arg.Any<CancellationToken>()).Returns(result);

    private void Fail(Exception exception) =>
        _starts.StartAsync(Arg.Any<WorkflowStartCommand>(), Arg.Any<CancellationToken>()).ThrowsAsync(exception);

    private static AutomationRunStart Start() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Occurred, Payload: null, InputParametersJson: null, RecordLogEntries: false, DroppedKeys: null);
}
