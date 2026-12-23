using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class CalledRunPolicyAlertTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static string Calling(Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } },
        },
        edges = Array.Empty<object>(),
    });

    private static CalledRunPolicyAlert Reconciler(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new CalledRunPolicyAlert(db.WorkflowStore(), new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()),
            new EfOpenAlertReader(scopes), new TestClock(Now), NullLogger<CalledRunPolicyAlert>.Instance);
    }

    private static Task<List<AlertRow>> ActiveAsync(ReeveDbContext db) =>
        db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == CalledRunPolicyAlert.Kind).ToListAsync();

    private static async Task<Guid> SeedAsync(ReeveDbContext db, Guid userId, string name, string definition, int? timeoutSeconds = null)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, definition, null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        if (timeoutSeconds is not null)
            await SetTimeoutAsync(db, workflow.Id, timeoutSeconds);
        return workflow.Id;
    }

    private static Task<int> SetTimeoutAsync(ReeveDbContext db, Guid workflowId, int? seconds) =>
        db.WorkflowStore().Workflows.Where(workflow => workflow.Id == workflowId)
            .ExecuteUpdateAsync(set => set.SetProperty(workflow => workflow.ExecutionTimeoutSeconds, seconds));

    [Fact]
    public async Task The_callers_of_a_workflow_with_its_own_policy_are_counted_and_named_until_the_policy_is_removed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var callee = await SeedAsync(db, userId, "Callee", SeededWorkflow.StartOnly, timeoutSeconds: 30);
        foreach (var index in Enumerable.Range(1, 7))
            await SeedAsync(db, userId, $"Caller {index}", Calling(callee));

        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        var open = (await ActiveAsync(db)).Should().ContainSingle("a second pass adds no alert").Subject;
        open.Message.Should().Contain(": 7 (").And.Contain("'Caller 1'").And.Contain("'Caller 5'")
            .And.Contain("and 2 more").And.NotContain("'Caller 6'");

        await SetTimeoutAsync(db, callee, null);
        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_set_of_callers_is_told_again_and_a_workflow_nobody_calls_raises_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var callee = await SeedAsync(db, userId, "Callee", SeededWorkflow.StartOnly, timeoutSeconds: 30);
        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().BeEmpty();

        await SeedAsync(db, userId, "First", Calling(callee));
        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().ContainSingle().Which.Message.Should().Contain(": 1 ('First')");

        await SeedAsync(db, userId, "Second", Calling(callee));
        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().ContainSingle().Which.Message.Should().Contain(": 2 ('First', 'Second')");
    }
}
