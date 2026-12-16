using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Editor;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowDraftPublisherTests
{
    private static readonly WorkflowBlockRegistry Blocks =
        new([new MathBlockFactory(), new AuthorizingSubWorkflowBlockFactory()], [], true);

    [Fact]
    public async Task A_chain_of_three_given_caller_first_is_published_callee_first()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_chain_of_three_given_caller_first_is_published_callee_first));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var ids = await CreateDraftsInOneHostTransactionAsync(db, userId,
            _ => Leaf(), previous => Calls(previous[0]), previous => Calls(previous[1]));
        var (c, b, a) = (ids[0], ids[1], ids[2]);

        var callerFirst = async () => await WorkflowContextForTests.EditorFor(db, Blocks).PublishAsync(userId, a);
        (await callerFirst.Should().ThrowAsync<WorkflowDoesNotCompileException>(
                "B has no published version yet, so A's call to it has no signature to compile against"))
            .Which.Diagnostics.Should().Contain(d => d.RuleId == CompilationRules.NodePortsUnresolved);
        db.ClearBoth();

        var outcomes = await WorkflowContextForTests.DraftPublisherFor(db, Blocks)
            .PublishAsync(userId, [a, b, c]);

        outcomes.Select(o => o.WorkflowId).Should().Equal([a, b, c], "outcomes answer in the order they were asked");
        outcomes.Should().NotBeEmpty().And.OnlyContain(o => o.VersionPublished && o.Diagnostics.Count == 0 && !o.PublishDeferred,
            "given caller first, only a callee-first publish can publish every one of the three");

        db.ClearBoth();
        (await db.WorkflowStore().Workflows.AsNoTracking()
                .Where(w => ids.Contains(w.Id) && w.CurrentVersionId != null).CountAsync())
            .Should().Be(3);
    }

    [Fact]
    public async Task One_that_does_not_compile_stays_a_draft_and_the_others_are_published()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(One_that_does_not_compile_stays_a_draft_and_the_others_are_published));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var ids = await CreateDraftsInOneHostTransactionAsync(db, userId,
            _ => Leaf(), _ => DoesNotCompile(), _ => Leaf());
        var (first, broken, last) = (ids[0], ids[1], ids[2]);

        var outcomes = await WorkflowContextForTests.DraftPublisherFor(db, Blocks)
            .PublishAsync(userId, ids);

        outcomes[0].VersionPublished.Should().BeTrue();
        outcomes[2].VersionPublished.Should().BeTrue("a refusal before it in the batch must not stop its publish");
        outcomes[1].VersionPublished.Should().BeFalse();
        outcomes[1].PublishDeferred.Should().BeFalse("a refusal is an answer, not a publish to retry");
        outcomes[1].Diagnostics.Should().Contain(d => d.RuleId == CompilationRules.WirePortUnknown);

        db.ClearBoth();
        var rows = await db.WorkflowStore().Workflows.AsNoTracking()
            .Where(w => ids.Contains(w.Id)).ToDictionaryAsync(w => w.Id);
        rows[first].CurrentVersionId.Should().NotBeNull();
        rows[last].CurrentVersionId.Should().NotBeNull();
        rows[broken].CurrentVersionId.Should().BeNull("the refused workflow stays installed as a draft");
        rows[broken].DraftVersionId.Should().NotBeNull();
    }

    [Fact]
    public async Task A_caller_of_one_that_does_not_compile_stays_a_draft_with_its_own_diagnostic()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_caller_of_one_that_does_not_compile_stays_a_draft_with_its_own_diagnostic));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var ids = await CreateDraftsInOneHostTransactionAsync(db, userId,
            _ => DoesNotCompile(), previous => Calls(previous[0]), _ => Leaf());

        var outcomes = await WorkflowContextForTests.DraftPublisherFor(db, Blocks)
            .PublishAsync(userId, [ids[1], ids[0], ids[2]]);

        outcomes[0].VersionPublished.Should().BeFalse();
        outcomes[0].Diagnostics.Should().Contain(d => d.RuleId == CompilationRules.NodePortsUnresolved,
            "its callee was never published, so the caller cannot be");
        outcomes[1].Diagnostics.Should().Contain(d => d.RuleId == CompilationRules.WirePortUnknown);
        outcomes[2].VersionPublished.Should().BeTrue();
    }

    private static async Task<Guid[]> CreateDraftsInOneHostTransactionAsync(
        Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid userId,
        params Func<IReadOnlyList<Guid>, string>[] definitions)
    {
        var ids = new List<Guid>();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var editor = WorkflowContextForTests.EditorFor(db, Blocks);
            foreach (var definition in definitions)
            {
                var created = await editor.CreateAsync(userId,
                    new CreateWorkflowRequest($"Draft {ids.Count}", null, SeededWorkflow.WellFormed(definition(ids))));
                created.PublishDeferred.Should().BeTrue("a create inside a host transaction is saved as a draft");
                ids.Add(created.Workflow.Id);
            }

            await tx.CommitAsync();
        }

        db.ClearBoth();
        return [.. ids];
    }

    private static string Leaf() => Canvas("math",
        new { id = "math", blockTypeId = "Math", configuration = new { A = 1, B = 2 } });

    private static string Calls(Guid callee) => Canvas("call",
        new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } });

    private static string DoesNotCompile() => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput" },
            new { id = "end", blockTypeId = "WorkflowOutput" },
        },
        edges = new object[]
        {
            new
            {
                id = "e1", sourceNodeId = "start", targetNodeId = "end",
                mappings = new Dictionary<string, object> { ["Result"] = new { type = "literal", literalValue = "x" } },
            },
        },
    });

    private static string Canvas(string nodeId, object node) => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "start", blockTypeId = "WorkflowInput" }, node },
        edges = new object[] { new { id = "e1", sourceNodeId = "start", targetNodeId = nodeId } },
    });
}
