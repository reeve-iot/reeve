using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class ScriptPluginAlertTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static string Definition(string blockTypeId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "n1", blockTypeId, position = new { x = 100, y = 0 }, configuration = new { Code = "return;" } },
        },
        edges = Array.Empty<object>(),
    });

    private static ScriptPluginAlert Reconciler(ReeveDbContext db, IDeploymentCapabilities? capabilities = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new ScriptPluginAlert(db, db.WorkflowStore(), capabilities ?? DeploymentCapabilities.All,
            new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()), new EfOpenAlertReader(scopes), new TestClock(Now),
            NullLogger<ScriptPluginAlert>.Instance);
    }

    private static Task<List<AlertRow>> ActiveAsync(ReeveDbContext db) =>
        db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == ScriptPluginAlert.Kind).ToListAsync();

    private static async Task<Guid> SeedAsync(ReeveDbContext db, Guid userId, string name, string definition)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, definition, null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        return workflow.Id;
    }

    private static async Task PublishAsync(ReeveDbContext db, Guid userId, Guid workflowId, string definition)
    {
        var store = db.WorkflowStore();
        var row = await store.Workflows.SingleAsync(w => w.Id == workflowId);
        var current = new WorkflowVersion(Guid.NewGuid(), workflowId, 2, definition, null, null, userId, Now, isPublished: true, publishedAtUtc: Now);
        store.WorkflowVersions.Add(current);
        row.SetCurrentVersion(current, Now);
        await store.SaveChangesAsync();
    }

    [Fact]
    public async Task Published_workflows_holding_the_script_block_raise_one_alert_counting_them_until_the_plugin_is_installed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await SeedAsync(db, userId, "Scripted", Definition("CSharpScript"));
        await SeedAsync(db, userId, "Lower case", Definition("csharpscript"));
        await SeedAsync(db, userId, "Plain", SeededWorkflow.StartOnly);
        await SeedAsync(db, userId, "Named in text only", Definition("GetDevices").Replace("return;", "CSharpScript", StringComparison.Ordinal));

        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        var open = (await ActiveAsync(db)).Should().ContainSingle("a second pass adds no alert").Subject;
        open.Message.Should().Contain(": 2;").And.Contain("C# Script (csharp-script)").And.Contain("plugin catalogue");

        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), WorkflowScriptingSwitch.ScriptPluginTypeId, "1.0.0", userId, Now));
        await db.SaveChangesAsync();
        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_count_follows_the_published_versions_and_the_alert_clears_when_none_holds_the_block()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var first = await SeedAsync(db, userId, "First", Definition("CSharpScript"));
        var second = await SeedAsync(db, userId, "Second", Definition("CSharpScript"));
        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().ContainSingle().Which.Message.Should().Contain(": 2;");

        await PublishAsync(db, userId, first, SeededWorkflow.StartOnly);
        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().ContainSingle().Which.Message.Should().Contain(": 1;");

        await PublishAsync(db, userId, second, SeededWorkflow.StartOnly);
        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task Another_installed_plugin_does_not_clear_it_and_switched_off_scripting_raises_none()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await SeedAsync(db, userId, "Scripted", Definition("CSharpScript"));
        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), "acme.csharp-script", "1.0.0", userId, Now));
        await db.SaveChangesAsync();

        await Reconciler(db, DeploymentCapabilities.Off(CapabilitySwitches.CSharpScripting)).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().BeEmpty("switched-off scripting has its own refusal and alert");

        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().ContainSingle();
    }
}
