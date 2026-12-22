using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowOwnerDeviceViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_device_hidden_from_a_workflows_owner_is_refused_to_its_fires_and_its_parked_runs_and_left_to_the_others()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "zigbee/hall", "Hall lamp", "Light", null, DeviceAvailability.Online, Now);
        var (viewerWorkflow, viewerRun) = await SeedOwnedRunAsync(db, (_, _) => { });
        var (hiddenWorkflow, hiddenRun) = await SeedOwnedRunAsync(db, Hidden(deviceId));
        var view = new WorkflowOwnerDeviceView(Scopes(db), NullLogger<WorkflowOwnerDeviceView>.Instance);

        (await view.OwnerMayViewAsync(viewerWorkflow, deviceId)).Should().Be(OwnerDeviceAnswer.MayView, "the owner's role lets it view the device");
        (await view.OwnerMayViewAsync(hiddenWorkflow, deviceId)).Should().Be(OwnerDeviceAnswer.MayNotView, "the device is hidden from this owner");
        (await view.RunsWhoseOwnerMayViewAsync([viewerRun, hiddenRun], deviceId, CancellationToken.None))
            .Should().BeEquivalentTo([viewerRun]);
    }

    [Fact]
    public async Task One_batch_of_owners_answers_each_owner_by_its_own_override_and_time_window()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var otherDeviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "zigbee/hall", "Hall lamp", "Light", null, DeviceAvailability.Online, Now);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, otherDeviceId, "zigbee/porch", "Porch lamp", "Light", null, DeviceAvailability.Online, Now);
        var (viewerWorkflow, viewerRun) = await SeedOwnedRunAsync(db, (_, _) => { });
        var (hiddenWorkflow, hiddenRun) = await SeedOwnedRunAsync(db, Hidden(deviceId));
        var (insideWorkflow, insideRun) = await SeedOwnedRunAsync(db, Window(deviceId, new TimeOnly(8, 0), new TimeOnly(17, 0)));
        var (outsideWorkflow, outsideRun) = await SeedOwnedRunAsync(db, Window(deviceId, new TimeOnly(20, 0), new TimeOnly(22, 0)));
        var (rolelessWorkflow, rolelessRun) = await SeedOwnedRunAsync(db, (_, _) => { }, withRole: false);
        var view = new WorkflowOwnerDeviceView(Scopes(db), NullLogger<WorkflowOwnerDeviceView>.Instance);

        var answers = await Task.WhenAll(
            view.OwnerMayViewAsync(viewerWorkflow, deviceId),
            view.OwnerMayViewAsync(hiddenWorkflow, deviceId),
            view.OwnerMayViewAsync(insideWorkflow, deviceId),
            view.OwnerMayViewAsync(outsideWorkflow, deviceId),
            view.OwnerMayViewAsync(hiddenWorkflow, otherDeviceId),
            view.OwnerMayViewAsync(rolelessWorkflow, deviceId));

        answers.Should().Equal(
            [
                OwnerDeviceAnswer.MayView, OwnerDeviceAnswer.MayNotView, OwnerDeviceAnswer.MayView, OwnerDeviceAnswer.MayNotView,
                OwnerDeviceAnswer.MayView, OwnerDeviceAnswer.MayNotView,
            ],
            "each owner is answered by its own roles, override and window, and a device hidden from one owner says nothing of another device");
        (await view.RunsWhoseOwnerMayViewAsync([viewerRun, hiddenRun, insideRun, outsideRun, rolelessRun], deviceId, CancellationToken.None))
            .Should().BeEquivalentTo([viewerRun, insideRun]);
        (await view.DevicesOwnerMayViewAsync(hiddenWorkflow, [deviceId, otherDeviceId], CancellationToken.None))
            .Should().BeEquivalentTo([otherDeviceId]);
    }

    [Fact]
    public async Task A_personal_access_token_caller_in_the_ambient_context_does_not_change_the_owners_answer()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "zigbee/hall", "Hall lamp", "Light", null, DeviceAvailability.Online, Now);
        var (workflowId, runId) = await SeedOwnedRunAsync(db, (_, _) => { });
        var ownerId = db.WorkflowStore().Workflows.Single(workflow => workflow.Id == workflowId).CreatedByUserId;
        var caller = new AmbientCaller();
        var view = new WorkflowOwnerDeviceView(Scopes(db, caller), NullLogger<WorkflowOwnerDeviceView>.Instance);

        caller.Signs(TokenWithoutPermissions(ownerId));
        (await new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), Clock(), currentUserAccessor: caller)
                .GetEffectiveDeviceAccessAsync(ownerId, deviceId)).CanView
            .Should().BeFalse("a token without permissions, read from the ambient caller, would refuse the device");

        var answer = await view.OwnerMayViewAsync(workflowId, deviceId);
        var devices = await view.DevicesOwnerMayViewAsync(workflowId, [deviceId], CancellationToken.None);
        var runs = await view.RunsWhoseOwnerMayViewAsync([runId], deviceId, CancellationToken.None);

        answer.Should().Be(OwnerDeviceAnswer.MayView, "a fire is answered from the owner's roles, not from the caller's token");
        devices.Should().BeEquivalentTo([deviceId]);
        runs.Should().BeEquivalentTo([runId]);
    }

    private static ClaimsPrincipal TokenWithoutPermissions(Guid ownerId) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, ownerId.ToString()), new Claim(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString())],
            "pat"));

    private sealed class AmbientCaller : ICurrentUserAccessor
    {
        private readonly AsyncLocal<ClaimsPrincipal?> _principal = new();

        public void Signs(ClaimsPrincipal principal) => _principal.Value = principal;

        public Guid? UserId => Guid.TryParse(_principal.Value?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

        public ClaimsPrincipal? Principal => _principal.Value;
    }

    private static Action<ReeveDbContext, Guid> Hidden(Guid deviceId) =>
        (db, ownerId) => db.DeviceAccessOverrides.Add(new DeviceAccessOverride(ownerId, deviceId, DeviceAccessOverrideMode.Hidden, Now));

    private static Action<ReeveDbContext, Guid> Window(Guid deviceId, TimeOnly start, TimeOnly end) =>
        (db, ownerId) => db.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), ownerId, deviceId, Now.DayOfWeek, start, end));

    private static async Task<(Guid WorkflowId, Guid ExecutionLogId)> SeedOwnedRunAsync(
        ReeveDbContext db, Action<ReeveDbContext, Guid> access, bool withRole = true)
    {
        var ownerId = Guid.NewGuid();
        await db.SeedUserAsync(ownerId);
        if (withRole)
            db.UserRoles.Add(new UserRole(ownerId, SeedIds.HouseholdMemberRoleId, Now));
        access(db, ownerId);
        await db.SaveChangesAsync();

#pragma warning disable CS0618
        var workflow = SeededWorkflow.New(Guid.NewGuid(), $"Owned by {ownerId:N}", null, "{}", null, null, true, ownerId, Now);
#pragma warning restore CS0618
        await db.SeedWorkflowAsync(workflow);
        var executionLogId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(
            executionLogId, null, workflow.Id, workflow.CurrentVersionId!.Value, null, WorkflowExecutionStatus.Running, Now, 1));
        await db.SaveBothAsync();
        return (workflow.Id, executionLogId);
    }

    private static IServiceScopeFactory Scopes(ReeveDbContext db, ICurrentUserAccessor? caller = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db.WorkflowStore());
        services.AddSingleton<IAuthorizationService>(new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), Clock(), currentUserAccessor: caller));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static ISystemClock Clock()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return clock;
    }
}
