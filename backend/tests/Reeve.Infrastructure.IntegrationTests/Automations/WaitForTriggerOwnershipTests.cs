using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WaitForTriggerOwnershipTests
{
    private sealed record Seeded(WorkflowBlockContext Context, Guid OwnerId, Guid OwnTriggerId, Guid ForeignTriggerId);

    private static async Task<Seeded> SeedAsync(string dbName)
    {
        var db = TestDbContextFactory.Create(dbName);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        await db.SeedUserAsync(owner);
        await db.SeedUserAsync(other);
        var ownTrigger = await SeedTriggerAsync(db, owner);
        var foreignTrigger = await SeedTriggerAsync(db, other);

        var services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false))
            .BuildServiceProvider();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = owner,
            Logger = NullLogger.Instance,
            Services = services
        };
        return new Seeded(context, owner, ownTrigger, foreignTrigger);
    }

    private static async Task<Guid> SeedTriggerAsync(ReeveDbContext db, Guid ownerId)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Trigger host", null, "{}", null, null, true, ownerId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var triggerId = Guid.NewGuid();
        await db.SeedWaitableTriggerAsync(workflow.Id, ownerId, triggerId);
        return triggerId;
    }

    private static Dictionary<string, object?> Inputs(params string[] triggerIds) => new()
    {
        ["TriggerIds"] = string.Join(",", triggerIds),
        ["TimeoutSeconds"] = 60L
    };

    private static Task<IReadOnlyDictionary<string, object?>> RunAsync(Seeded seeded, params string[] triggerIds) =>
        new WaitForTriggerBlock(TimeProvider.System).ExecuteAsync(Inputs(triggerIds), seeded.Context, CancellationToken.None);

    private static string[] ParkedOn(WorkflowSuspendException exception) =>
        JsonSerializer.Deserialize<WaitForTriggerConfig>(
            exception.SuspendResult.ConfigJson,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!.TriggerIds;

    [Fact]
    public async Task A_trigger_of_the_workflow_owners_automation_parks_the_run_on_it()
    {
        var seeded = await SeedAsync(nameof(A_trigger_of_the_workflow_owners_automation_parks_the_run_on_it));

        var parked = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => RunAsync(seeded, seeded.OwnTriggerId.ToString()));

        parked.SuspendResult.Kind.Should().Be(WorkflowSuspensionKind.WaitForTrigger);
        ParkedOn(parked).Should().Equal(seeded.OwnTriggerId.ToString());
    }

    [Fact]
    public async Task A_hand_typed_spelling_of_an_own_trigger_id_parks_in_the_spelling_a_fire_looks_up()
    {
        var seeded = await SeedAsync(nameof(A_hand_typed_spelling_of_an_own_trigger_id_parks_in_the_spelling_a_fire_looks_up));

        var parked = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => RunAsync(seeded, $"{{{seeded.OwnTriggerId.ToString().ToUpperInvariant()}}}", seeded.OwnTriggerId.ToString("N")));

        ParkedOn(parked).Should().Equal(seeded.OwnTriggerId.ToString(), seeded.OwnTriggerId.ToString());
    }

    [Fact]
    public async Task A_trigger_of_another_users_automation_is_refused_and_the_run_does_not_park()
    {
        var seeded = await SeedAsync(nameof(A_trigger_of_another_users_automation_is_refused_and_the_run_does_not_park));

        var act = () => RunAsync(seeded, seeded.ForeignTriggerId.ToString());

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task One_foreign_trigger_among_own_ones_refuses_the_whole_list()
    {
        var seeded = await SeedAsync(nameof(One_foreign_trigger_among_own_ones_refuses_the_whole_list));

        var act = () => RunAsync(seeded, seeded.OwnTriggerId.ToString(), seeded.ForeignTriggerId.ToString());

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task An_unknown_trigger_id_is_refused()
    {
        var seeded = await SeedAsync(nameof(An_unknown_trigger_id_is_refused));

        var act = () => RunAsync(seeded, Guid.NewGuid().ToString());

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
