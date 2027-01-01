using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;
using ContractFailoverPolicy = Reeve.Contracts.Devices.FailoverPolicy;
using DomainFailoverPolicy = Reeve.Domain.Entities.FailoverPolicy;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class HiddenDeviceAnswersNotFoundTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-21T12:00:00Z");

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly ICurrentUserAccessor accessor = Substitute.For<ICurrentUserAccessor>();
    private readonly Guid memberId = Guid.NewGuid();
    private readonly Guid hiddenId = Guid.NewGuid();
    private readonly Guid visibleId = Guid.NewGuid();

    public HiddenDeviceAnswersNotFoundTests()
    {
        var permissionId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        db.Permissions.Add(new Permission(permissionId, PermissionCodes.DevicesView, "Devices view", "View devices", true));
        db.Roles.Add(new Role(roleId, "Viewer", "Viewer role", false));
        db.RolePermissions.Add(new RolePermission(roleId, permissionId));
        db.Users.Add(new User(memberId, $"u{memberId:N}", "Member", null, UserStatus.Active, false));
        db.UserRoles.Add(new UserRole(memberId, roleId, Now));
        foreach (var id in new[] { hiddenId, visibleId })
        {
            var source = new DeviceSource(Guid.NewGuid(), $"ext-{id:N}", "Vacuum", null, Now);
            db.LogicalDevices.Add(new LogicalDevice(id, "Vacuum", $"Vacuum {id:N}", null, source, Now));
        }
        db.SaveChanges();
        accessor.UserId.Returns(memberId);
        accessor.Principal.Returns((ClaimsPrincipal?)null);
    }

    public void Dispose() => db.Dispose();

    private DeviceAreaLabelService AreaLabels() => new(
        db, authz, TestAccessContexts.Create(db, authz, accessor), new TestClock(Now));

    private void TokenScopeCovers(Guid deviceId)
    {
        var token = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, memberId.ToString())], "pat"));
        accessor.Principal.Returns(token);
        authz.FilterDevicesWithinPatScopeAsync(token, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlySet<Guid>)call.ArgAt<IReadOnlyCollection<Guid>>(1).Where(id => id == deviceId).ToHashSet());
        authz.IsDeviceWithinPatScopeAsync(token, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Guid>(1) == deviceId);
    }

    [Fact]
    public async Task Reading_the_area_names_of_a_device_hidden_from_the_caller_answers_not_found()
    {
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(memberId, hiddenId, DeviceAccessOverrideMode.Hidden, Now));
        await db.SaveChangesAsync();
        var service = AreaLabels();

        await service.Invoking(s => s.GetAsync(memberId, hiddenId)).Should().ThrowAsync<DeviceNotFoundException>();
        (await service.GetAsync(memberId, visibleId)).Labels.Should().BeEmpty();
    }

    [Fact]
    public async Task Reading_the_area_names_of_a_device_outside_the_token_scope_answers_not_found()
    {
        TokenScopeCovers(visibleId);
        var service = AreaLabels();

        await service.Invoking(s => s.GetAsync(memberId, hiddenId)).Should().ThrowAsync<DeviceNotFoundException>();
        (await service.GetAsync(memberId, visibleId)).Labels.Should().BeEmpty();
    }

    [Fact]
    public async Task Managing_a_logical_device_outside_the_token_scope_answers_not_found()
    {
        TokenScopeCovers(visibleId);
        authz.GetPermissionCodesAsync(memberId, Arg.Any<CancellationToken>()).Returns([PermissionCodes.DevicesManage]);
        authz.GetEffectiveDeviceAccessAsync(memberId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), true, true, "RolePermissions", null));
        var service = new LogicalDeviceService(
            db, Substitute.For<IDeviceModelGate>(), Substitute.For<IDeviceModelJobSignal>(), new TestClock(Now),
            Substitute.For<ILogicalDeviceRealtimeNotifier>(), NullLogger<LogicalDeviceService>.Instance, accessor, authz,
            Substitute.For<IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Substitute.For<ISourceRemovalNotifier>(),
            Substitute.For<IWorkflowDraftRewriter>(),
            new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(db), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());

        await service.Invoking(s => s.SetFailoverPolicyAsync(hiddenId, ContractFailoverPolicy.Sticky))
            .Should().ThrowAsync<LogicalDeviceNotFoundException>();
        await service.SetFailoverPolicyAsync(visibleId, ContractFailoverPolicy.Sticky);

        var policies = await db.LogicalDevices.AsNoTracking().ToDictionaryAsync(d => d.Id, d => d.FailoverPolicy);
        policies[visibleId].Should().Be(DomainFailoverPolicy.Sticky);
        policies[hiddenId].Should().NotBe(DomainFailoverPolicy.Sticky);
    }
}
