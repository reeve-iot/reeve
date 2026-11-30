using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowDraftPublisherOutcomeTests : IDisposable
{
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly ReeveDbContext db;
    private readonly ReeveDbContext coreDb;
    private readonly IWorkflowEditor editor = Substitute.For<IWorkflowEditor>();
    private readonly IDeviceModelRevalidator modelRevalidator = Substitute.For<IDeviceModelRevalidator>();

    public WorkflowDraftPublisherOutcomeTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        coreDb = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    }

    public void Dispose()
    {
        db.Dispose();
        coreDb.Dispose();
    }

    [Fact]
    public async Task A_publish_that_cannot_be_answered_is_deferred_and_the_next_one_still_runs()
    {
        var (faulted, next) = (await DraftAsync(), await DraftAsync());
        editor.PublishAsync(UserId, faulted, Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowCompilationUnansweredException(faulted, Guid.NewGuid(), new TimeoutException()));
        var nextVersion = Guid.NewGuid();
        editor.PublishAsync(UserId, next, Arg.Any<CancellationToken>())
            .Returns(new WorkflowEditResult(Shown(next), nextVersion, 1, VersionPublished: true));

        var outcomes = await Publisher().PublishAsync(UserId, [faulted, next]);

        outcomes[0].Should().BeEquivalentTo(new
        {
            WorkflowId = faulted, Outcome = WorkflowSaveOutcome.PublishDeferred, VersionPublished = false, PublishDeferred = true,
        });
        outcomes[0].VersionId.Should().NotBeNull("the draft that waits is named");
        outcomes[0].Diagnostics.Should().BeEmpty();
        outcomes[1].Should().BeEquivalentTo(new { Outcome = WorkflowSaveOutcome.Published, VersionId = (Guid?)nextVersion, VersionNumber = (int?)1 });
        await editor.Received(1).PublishAsync(UserId, next, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_workflow_with_no_draft_has_nothing_to_publish()
    {
        var workflowId = Guid.NewGuid();

        var outcomes = await Publisher().PublishAsync(UserId, [workflowId]);

        outcomes.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            WorkflowId = workflowId, Outcome = WorkflowSaveOutcome.Unchanged, VersionId = (Guid?)null, VersionPublished = false,
            PublishDeferred = false,
        });
        await editor.DidNotReceiveWithAnyArgs().PublishAsync(default, default, default);
    }

    [Fact]
    public async Task A_published_import_revalidates_the_workflow_and_its_dependents()
    {
        var workflowId = await DraftAsync();
        editor.PublishAsync(UserId, workflowId, Arg.Any<CancellationToken>())
            .Returns(new WorkflowEditResult(Shown(workflowId), Guid.NewGuid(), 1, VersionPublished: true));

        await Publisher().PublishAsync(UserId, [workflowId]);

        await modelRevalidator.Received(1).RevalidateObjectAsync(
            "workflow", workflowId, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await modelRevalidator.Received(1).RevalidateCallersOfWorkflowAsync(workflowId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unpublished_import_does_not_revalidate_device_references()
    {
        var workflowId = await DraftAsync();
        editor.PublishAsync(UserId, workflowId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowDoesNotCompileException(
                [new CompilationDiagnostic("block-type-unknown", "No block is registered.")], workflowId, Guid.NewGuid()));

        await Publisher().PublishAsync(UserId, [workflowId]);

        await modelRevalidator.DidNotReceive().RevalidateObjectAsync(
            "workflow", Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await modelRevalidator.DidNotReceive().RevalidateCallersOfWorkflowAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_publish_inside_the_host_transaction_is_thrown_to_the_caller()
    {
        var workflowId = await DraftAsync();
        editor.PublishAsync(UserId, workflowId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowPublishInHostTransactionException(workflowId));

        var act = async () => await Publisher().PublishAsync(UserId, [workflowId]);

        await act.Should().ThrowAsync<WorkflowPublishInHostTransactionException>();
    }

    [Fact]
    public async Task A_draft_the_reader_refuses_stays_a_draft_that_does_not_compile_and_says_why()
    {
        var workflowId = await DraftAsync();
        editor.PublishAsync(UserId, workflowId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new ReeveWorkflow.Core.Execution.InvalidWorkflowDefinitionException("the stored text is not a definition"));

        var outcomes = await Publisher().PublishAsync(UserId, [workflowId]);

        outcomes.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Outcome = WorkflowSaveOutcome.DraftDoesNotCompile, VersionPublished = false, PublishDeferred = false,
        }, "a text no reader reads is refused for good, never offered to publish again later");
        var diagnostic = outcomes[0].Diagnostics.Should().ContainSingle().Subject;
        diagnostic.RuleId.Should().Be(CompilationRules.DefinitionUnreadable);
        diagnostic.Message.Should().Contain("the stored text is not a definition");
    }

    private static ReeveWorkflow.Abstractions.WorkflowResponse Shown(Guid workflowId) => new(
        workflowId, "Draft", null, null, "{}", null, null, false, null, null, null, UserId, DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch, null, null);

    [Fact]
    public async Task A_rescan_fault_does_not_report_as_publish_deferred()
    {
        var workflowId = await DraftAsync();
        editor.PublishAsync(UserId, workflowId, Arg.Any<CancellationToken>())
            .Returns(new WorkflowEditResult(Shown(workflowId), Guid.NewGuid(), 1, VersionPublished: true));
        modelRevalidator.RevalidateObjectAsync(
            "workflow", Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Scan failed"));

        var outcomes = await Publisher().PublishAsync(UserId, [workflowId]);

        outcomes[0].Outcome.Should().Be(WorkflowSaveOutcome.Published);
    }

    private WorkflowDraftPublisher Publisher() =>
        new(db.WorkflowStore(), coreDb, editor, modelRevalidator, NullLogger<WorkflowDraftPublisher>.Instance);

    private async Task<Guid> DraftAsync()
    {
        var now = DateTimeOffset.UtcNow;
        const string definition = """{"nodes":[],"edges":[]}""";
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Draft", null, definition, null, null, true, UserId, now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.WorkflowStore().SaveChangesAsync();
        var draft = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, definition, null, null, UserId, now);
        db.WorkflowStore().WorkflowVersions.Add(draft);
        workflow.SetDraftVersion(draft, now);
        await db.WorkflowStore().SaveChangesAsync();
        return workflow.Id;
    }
}
