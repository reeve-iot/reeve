using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowStartTreeTests
{
    private static readonly Guid Owner = Guid.NewGuid();

    private readonly StartScope world = new();

    [Fact]
    public async Task Every_reachable_version_is_pinned_and_read_once()
    {
        var shared = world.Add(Owner);
        var middle = world.Add(Owner, shared.Id);
        var root = world.Add(Owner, middle.Id, shared.Id);

        var tree = await Read(root.Id);

        tree.Root.Should().Be(new WorkflowStartVersion(root, root.CurrentVersion!));
        tree.Callees.Should().BeEquivalentTo(
        [
            new WorkflowStartVersion(middle, middle.CurrentVersion!),
            new WorkflowStartVersion(shared, shared.CurrentVersion!),
        ]);
        tree.Pins.Should().BeEquivalentTo(new Dictionary<Guid, Guid>
        {
            [root.Id] = root.CurrentVersion!.Id,
            [middle.Id] = middle.CurrentVersion!.Id,
            [shared.Id] = shared.CurrentVersion!.Id,
        });
        foreach (var id in new[] { root.Id, middle.Id, shared.Id })
        {
            await world.Store.Received(1).LoadAsync(id, Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task A_callee_with_unresolved_import_references_refuses_the_start()
    {
        var broken = world.Add(Owner);
        broken.SetImportWarnings("[]");
        var root = world.Add(Owner, broken.Id);

        var read = () => Read(root.Id);

        (await read.Should().ThrowAsync<WorkflowValidationException>()).Which.Message
            .Should().Contain(broken.Id.ToString()).And.Contain("import references");
    }

    [Fact]
    public async Task A_callee_that_is_missing_unpublished_or_not_referenceable_is_left_out()
    {
        var unpublished = world.Unpublished(Owner);
        var foreign = world.Add(Guid.NewGuid());
        var root = world.Add(Owner, Guid.NewGuid(), unpublished.Id, foreign.Id);

        var tree = await Read(root.Id);

        tree.Callees.Should().BeEmpty();
        tree.Pins.Keys.Should().Equal(root.Id);
    }

    [Fact]
    public async Task A_callee_of_a_callee_is_judged_for_the_owner_of_the_root()
    {
        var other = Guid.NewGuid();
        var leaf = world.Add(other);
        var middle = world.Add(Owner, leaf.Id);
        var root = world.Add(Owner, middle.Id);

        var tree = await Read(root.Id);

        tree.Pins.Keys.Should().BeEquivalentTo([root.Id, middle.Id]);
        await world.Authorization.Received(1).MayReferenceWorkflowAsync(Owner, leaf, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_missing_workflow_is_not_found()
    {
        var read = () => Read(Guid.NewGuid());

        await read.Should().ThrowExactlyAsync<WorkflowNotFoundException>();
    }

    [Fact]
    public async Task A_workflow_with_no_published_version_is_refused()
    {
        var root = world.Unpublished(Owner);

        var read = () => Read(root.Id);

        await read.Should().ThrowExactlyAsync<WorkflowValidationException>()
            .WithMessage("Workflow has no published version.");
    }

    [Fact]
    public async Task A_workflow_with_unresolved_imports_is_refused()
    {
        var root = world.Add(Owner);
        root.SetImportWarnings("[]");

        var read = () => Read(root.Id);

        await read.Should().ThrowExactlyAsync<WorkflowValidationException>().WithMessage(
            "Workflow cannot be executed because it has import references this host could not resolve. "
            + "Edit the workflow to fix the references, or re-import with the correct mappings.");
    }

    private Task<WorkflowStartTree> Read(Guid workflowId) =>
        WorkflowStartTree.ReadAsync(world.Scope, workflowId, CancellationToken.None);
}
