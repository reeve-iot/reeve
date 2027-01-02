using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

internal static class DeviceDefinitions
{
    public static async Task<DeviceDefinition> ReadAsync(ReeveDbContext db, ISystemClock clock, Guid deviceId)
    {
        db.ChangeTracker.Clear();
        var user = new User(Guid.NewGuid(), $"reader-{Guid.NewGuid():N}", "Reader", $"{Guid.NewGuid():N}@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, clock.UtcNow));
        await db.SaveChangesAsync();

        var authorization = new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var accessContexts = TestAccessContexts.Create(db, authorization, accessor);
        var devices = TestDeviceServices.Create(
            db,
            clock,
            plugins: TestPluginInstanceManagers.Build(),
            authorization: authorization,
            accessor: accessor,
            accessContexts: accessContexts);
        var physical = new PhysicalDeviceService(
            db, clock, accessor, authorization, accessContexts, TestPluginInstanceManagers.Build(), TestSessionLoss.None(),
            new FakeLiveDeviceStates(),
            PluginViews.Over(db));

        var device = await devices.GetTypedDeviceAsync(user.Id, deviceId);
        var sourceIds = await db.DeviceSources.Where(source => EF.Property<Guid>(source, "LogicalDeviceId") == deviceId)
            .OrderBy(source => source.Priority)
            .Select(source => source.Id).ToListAsync();
        var sources = new List<DeviceSourceRead>();
        foreach (var sourceId in sourceIds)
        {
            var detail = await physical.GetPhysicalDeviceAsync(user.Id, sourceId);
            sources.Add(new DeviceSourceRead(sourceId, detail.DeviceType, detail.AvailabilityDescriptor));
        }

        return new DeviceDefinition(deviceId, device.DeviceType, device.AvailabilityDescriptor, sources);
    }
}

internal sealed record DeviceDefinition(
    Guid DeviceId,
    string DeviceType,
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor,
    IReadOnlyList<DeviceSourceRead> Sources);

internal sealed record DeviceSourceRead(
    Guid DeviceSourceId,
    string DeviceType,
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor);
