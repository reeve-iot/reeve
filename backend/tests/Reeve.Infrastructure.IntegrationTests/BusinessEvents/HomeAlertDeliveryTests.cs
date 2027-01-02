using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Tests.Shared;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class HomeAlertDeliveryTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DeviceRemovedWorld.Now;

    private DeviceRemovedWorld world = null!;

    public async ValueTask InitializeAsync() => world = await DeviceRemovedWorld.StartAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    private async Task ChangeAsync(Func<ReeveDbContext, IBusinessEvents, Task> change)
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await change(db, world.Main.GetRequiredService<IBusinessEvents>());
        await db.SaveChangesAsync();
    }

    private async Task<string?> MessageAsync(string kind)
    {
        await using var db = world.Open();
        return (await db.AlertRows.AsNoTracking().SingleOrDefaultAsync(row => row.Active && row.Kind == kind))?.Message;
    }

    private async Task<Guid> UserAsync()
    {
        await using var db = world.Open();
        var id = Guid.NewGuid();
        await db.SeedUserAsync(id);
        return id;
    }

    private SceneService Scenes(IServiceProvider scope)
    {
        var db = scope.GetRequiredService<ReeveDbContext>();
        var events = world.Main.GetRequiredService<IBusinessEvents>();
        return new SceneService(db, StoredViews.Devices(db), StoredViews.HeldObjects(db), events, new TestClock(Now), Substitute.For<Reeve.Application.Devices.IDeviceService>(),
            Substitute.For<IAuditWriter>(), findings: new ObjectFindings(db, events),
            modelFindingQuery: Substitute.For<IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<IServiceScopeFactory>());
    }

    [Fact]
    public async Task A_removed_device_raises_for_its_scene_and_removing_the_scene_clears_the_alert()
    {
        var userId = await UserAsync();
        var device = await world.AddDeviceAsync();
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, device.Id, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        await ChangeAsync((db, _) =>
        {
            db.Scenes.Add(scene);
            return Task.CompletedTask;
        });

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RemoveAsync(device.Id);
        }

        await world.Changes.NextAsync();
        (await MessageAsync(MissingReferenceAlerts.SceneKind)).Should().Contain("'Evening'");

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await Scenes(scope.ServiceProvider).DeleteSceneAsync(userId, scene.Id);
        }

        await world.Changes.NextAsync();
        (await MessageAsync(MissingReferenceAlerts.SceneKind)).Should().BeNull();
    }

    [Fact]
    public async Task Installing_the_script_plugin_clears_the_alert_of_the_workflows_that_need_it()
    {
        var userId = await UserAsync();
        await using (var db = world.Open())
        {
            await db.SeedWorkflowAsync(SeededWorkflow.New(Guid.NewGuid(), "Script", null,
                """{"nodes":[{"id":"n","blockTypeId":"CSharpScript","configuration":{}}],"edges":[]}""", null, null, true, userId, Now, null));
        }

        await ChangeAsync((db, events) =>
        {
            events.Raise(db, new PluginTypeChanged(WorkflowScriptingSwitch.ScriptPluginTypeId));
            return Task.CompletedTask;
        });
        await world.Changes.NextAsync();
        (await MessageAsync(ScriptPluginAlert.Kind)).Should().NotBeNull();

        await ChangeAsync((db, events) => PluginInstallationWriter.UpsertAsync(db, events, Guid.NewGuid(),
            WorkflowScriptingSwitch.ScriptPluginTypeId, "1.0.0", userId, Now, CancellationToken.None));

        await world.Changes.NextAsync();
        (await MessageAsync(ScriptPluginAlert.Kind)).Should().BeNull();
    }

    [Fact]
    public async Task The_alert_of_a_replaced_device_follows_the_name_and_the_removal_of_its_replacement()
    {
        var replaced = await world.AddDeviceAsync();
        var replacement = await world.AddDeviceAsync();
        await using (var db = world.Open())
        {
            await db.LogicalDevices.Where(device => device.Id == replaced.Id).ExecuteUpdateAsync(set => set
                .SetProperty(device => device.RetiredAtUtc, Now)
                .SetProperty(device => device.ReplacedByDeviceId, replacement.Id));
        }

        await ChangeAsync((db, events) =>
        {
            db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), replaced.Id, "scene", Guid.NewGuid(), "action:one",
                "device.capability.missing", "Missing.", FindingSeverity.Error, null, Now));
            events.Raise(db, new FindingsChanged([replaced.Id]));
            return Task.CompletedTask;
        });
        await world.Changes.NextAsync();

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RenameAsync(replacement.Id, "Newcomer");
        }

        await world.Changes.NextAsync();
        (await MessageAsync("device.dependencies_broken")).Should().Contain("'Newcomer'");

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RemoveAsync(replacement.Id);
        }

        await world.Changes.NextAsync();
        (await MessageAsync("device.dependencies_broken")).Should().Contain("has since been removed");
    }

    [Fact]
    public async Task The_alert_that_names_the_callers_of_a_workflow_follows_their_new_name()
    {
        var userId = await UserAsync();
        var callee = Guid.NewGuid();
        var caller = Guid.NewGuid();
        await using (var db = world.Open())
        {
            await db.SeedWorkflowAsync(SeededWorkflow.New(callee, "Callee", null, SeededWorkflow.StartOnly, null, null, true, userId, Now, null));
            await db.SeedWorkflowAsync(SeededWorkflow.New(caller, "Caller", null,
                JsonSerializer.Serialize(new
                {
                    nodes = new[] { new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } } },
                    edges = Array.Empty<object>(),
                }), null, null, true, userId, Now, null));
            await db.WorkflowStore().Workflows.Where(workflow => workflow.Id == callee)
                .ExecuteUpdateAsync(set => set.SetProperty(workflow => workflow.ExecutionTimeoutSeconds, 30));
        }

        await ChangeAsync((db, events) =>
        {
            events.Raise(db, new WorkflowFactsChanged([callee]));
            return Task.CompletedTask;
        });
        await world.Changes.NextAsync();
        (await MessageAsync(CalledRunPolicyAlert.Kind)).Should().Contain("'Caller'");

        await using (var db = world.Open())
        {
            await db.WorkflowStore().Workflows.Where(workflow => workflow.Id == caller)
                .ExecuteUpdateAsync(set => set.SetProperty(workflow => workflow.Name, "Porch"));
        }

        await ChangeAsync((db, events) =>
        {
            events.Raise(db, new ObjectRenamed(HomeObjectKind.Workflow, caller));
            return Task.CompletedTask;
        });

        await world.Changes.NextAsync();
        (await MessageAsync(CalledRunPolicyAlert.Kind)).Should().Contain("'Porch'");
    }

    [Fact]
    public async Task A_new_name_of_a_replaced_physical_device_reaches_the_stuck_collapse_and_the_alert_bus()
    {
        var target = await world.AddDeviceAsync();
        var replaced = await world.AddDeviceAsync(target.Sources.Single().PluginInstanceId);
        var source = replaced.Sources.Single();
        var request = new CollapseRequest(source.PluginInstanceId, target.Sources.Single().ExternalId,
            [new CollapseReplacement(source.ExternalId, null, null, target.Sources.Single().ExternalId, 1)], []);
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Collapse, target.Sources.Single().Id, target.Id,
            CollapseWithRehome.WriteRequest(request), null, null, Now);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Attempts))!.SetValue(job, 5);
        var published = System.Threading.Channels.Channel.CreateUnbounded<string>();
        world.Bus.PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            published.Writer.TryWrite(call.Arg<RepairsIssueRaisedEvent>().Message);
            return Task.CompletedTask;
        });
        await ChangeAsync((db, events) =>
        {
            db.DeviceModelJobs.Add(job);
            events.Raise(db, new CollapseJobChanged(job.Id, "sources changed"));
            return Task.CompletedTask;
        });
        await world.Changes.NextAsync();

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RenameSourceAsync(source.Id, "Old plug");
        }

        await world.Changes.NextAsync();
        (await MessageAsync("plugin.issue")).Should().Contain("'Old plug'").And.Contain("sources changed");
        using var hang = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        (await published.Reader.ReadAsync(hang.Token)).Should().Contain($"'{source.ExternalId}'");
        (await published.Reader.ReadAsync(hang.Token)).Should().Contain("'Old plug'");
    }
}
