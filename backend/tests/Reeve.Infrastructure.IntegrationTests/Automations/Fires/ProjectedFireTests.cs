using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Application.Generations;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

[Collection("InfrastructureIntegration")]
public sealed class ProjectedFireTests
{
    [Fact]
    public async Task A_fire_that_an_all_match_sibling_holds_back_sends_only_the_lookup_of_waiting_runs()
    {
        await using var machine = await MachineFireRig.StartAsync();
        var trigger = await machine.TriggerAsync(machine.World.WorkflowId, BuiltInTriggerTypes.StateChange, "{}");
        var db = machine.Database;
        var automation = await db.Automations.SingleAsync(row => row.Id == trigger.AutomationId);
        automation.Update(
            automation.Name, null, automation.WorkflowId, automation.InputParametersJson, DateTimeOffset.UtcNow,
            triggerMatchMode: AutomationTriggerMatchMode.All);
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, BuiltInTriggerTypes.DeviceEvent, "{}", true, DateTimeOffset.UtcNow));
        db.UserRoles.Add(new UserRole(WorkflowRunWorld.Owner, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        var access = AccessViews.Of(AccessViews.Read(db));
        var (rows, triggers) = await AutomationStateLoader.LoadAsync(db, CancellationToken.None);
        var commands = new CommandCounter();
        await using var services = FiresForTests.Services(machine.World.Cluster.ConnectionString, commands);
        await using var counted = services.CreateAsyncScope();
        var countedDb = counted.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var authorization = new ServiceCollection()
            .AddScoped<IAuthorizationService>(_ => new AuthorizationService(
                countedDb, access, HomeConfigs.Default, new TestClock(DateTimeOffset.UtcNow)))
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var host = machine.World.WakingHost(machine.World.Cluster.Silos[0]);
        var waker = new WorkflowRunWaker(
            new EfMachineRunStore(scopes), host.GetRequiredService<IBackendCluster>(),
            host.GetRequiredService<WorkflowRunCalls>(), NullLogger<WorkflowRunWaker>.Instance);
        using var fires = FiresForTests.Over(
            scopes, machine.RunStarts(FiresForTests.Notes(scopes)), waker,
            automations: new Loaded(AutomationState.Build(rows, triggers)),
            ownerDeviceView: new WorkflowOwnerDeviceView(
                authorization.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkflowOwnerDeviceView>.Instance));

        var result = await fires.FireAsync(FireOf(trigger) with { FiringDeviceId = Guid.NewGuid() }, CancellationToken.None);

        result.Should().Be(AutomationFireResult.NotStarted);
        commands.Commands.Should().ContainSingle().Which.Should().Contain("machine_run_waits");
    }

    [Fact]
    public async Task An_automation_made_after_this_replica_loaded_its_projection_starts()
    {
        await using var machine = await MachineFireRig.StartAsync();
        await using var replica = await AutomationReplica.StartAsync(machine);
        var trigger = await machine.TriggerAsync(machine.World.WorkflowId, BuiltInTriggerTypes.DeviceEvent, "{}");

        (await replica.Fires.FireAsync(FireOf(trigger), CancellationToken.None)).Should().Be(AutomationFireResult.Started);

        await replica.StopAsync();
        (await machine.FinishedRunsAsync(machine.World.WorkflowId)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_automation_switched_on_after_this_replica_loaded_its_projection_starts()
    {
        await using var machine = await MachineFireRig.StartAsync();
        var trigger = await machine.TriggerAsync(machine.World.WorkflowId, BuiltInTriggerTypes.DeviceEvent, "{}");
        var automation = await machine.Database.Automations.SingleAsync(row => row.Id == trigger.AutomationId);
        automation.SetEnabled(false, DateTimeOffset.UtcNow);
        await machine.Database.SaveChangesAsync();
        await using var replica = await AutomationReplica.StartAsync(machine);
        automation.SetEnabled(true, DateTimeOffset.UtcNow);
        await machine.Database.SaveChangesAsync();

        (await replica.Fires.FireAsync(FireOf(trigger), CancellationToken.None)).Should().Be(AutomationFireResult.Started);

        await replica.StopAsync();
        (await machine.FinishedRunsAsync(machine.World.WorkflowId)).Should().ContainSingle();
    }

    private static AutomationFire FireOf(AutomationTrigger trigger) =>
        new(trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, DateTimeOffset.UtcNow, null, null, null);

    private sealed class Loaded(AutomationState state) : IConfigView<AutomationState>
    {
        public AutomationState? TryGet() => state;
    }
}
