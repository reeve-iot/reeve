using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Editor = ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowDraftRewriterRefusalTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Key = "outlet.isOn";

    private static string Naming(Guid device) => SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "n", blockTypeId = "SetDeviceState", position = new { x = 0, y = 0 }, configuration = new { DeviceId = device.ToString(), CanonicalCapabilityKey = Key } } },
        edges = Array.Empty<object>(),
    }));

    [Fact]
    public async Task A_refused_editor_call_is_undone_while_the_rest_of_the_gates_transaction_commits()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"draft-refusal-{Guid.NewGuid():N}");
        var (user, homeId, roomId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (oldDevice, newDevice) = (Guid.NewGuid(), Guid.NewGuid());
        await db.SeedUserAsync(user);
        db.SeedHome(homeId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Before the refusal", null, Naming(Guid.NewGuid()), null, null, true, user, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var seedStore = db.WorkflowStore();
        var draft = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, Naming(oldDevice), null, null, user, Now);
        seedStore.WorkflowVersions.Add(draft);
        await seedStore.SaveChangesAsync();
        workflow.SetDraftVersion(draft, Now);
        await seedStore.SaveChangesAsync();

        await using var workflowDb = new WorkflowDbContext(new DbContextOptionsBuilder<WorkflowDbContext>()
            .WithApplicationServices().UseNpgsql(db.Database.GetDbConnection()).UseWorkflowPostgreSqlSchema().Options);
        var editor = Substitute.For<Editor.IWorkflowEditor>();
        editor.UpdateAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => WriteThenRefuseAsync());
        async Task<Editor.WorkflowEditResult> WriteThenRefuseAsync()
        {
            await workflowDb.Workflows.Where(row => row.Id == workflow.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Name, "tagged"));
            throw new Editor.InvalidWorkflowEditRequestException("refused");
        }

        var map = Substitute.For<IDeviceReferenceMap>();
        map.MapDeviceKey(oldDevice, Key).Returns((newDevice, Key));
        var rewriter = new WorkflowDraftRewriter(db, workflowDb, editor);

        WorkflowDraftRewriteResult result;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await workflowDb.Database.UseTransactionAsync(transaction.GetDbTransaction());
            db.Rooms.Add(new Room(roomId, homeId, $"Room_{roomId:N}", 0, "icon", Now));
            await db.SaveChangesAsync();

            result = await rewriter.RewriteAsync(map, [oldDevice], [workflow.Id], CancellationToken.None);

            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        result.RewrittenWorkflowIds.Should().BeEmpty();
        result.Skipped.Should().ContainSingle().Which.Should().Contain("refused");
        (await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(row => row.Id == workflow.Id)).Name
            .Should().Be("Before the refusal", "what the refused call wrote is not committed with the gate's transaction");
        (await db.Rooms.AsNoTracking().AnyAsync(room => room.Id == roomId)).Should().BeTrue("the gate's own changes still commit");
    }
}
