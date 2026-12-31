using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

internal static class DeviceDefinitions
{
    public static IDeviceDefinitionAnnouncer Announcer(ReeveDbContext db, IDeviceRealtimeNotifier notifier)
    {
        var connectionString = db.Database.GetConnectionString();
        var services = new ServiceCollection();
        services.AddSingleton(notifier);
        services.AddScoped(_ => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithApplicationServices().Options));
        return new DeviceDefinitionAnnouncer(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DeviceDefinitionAnnouncer>.Instance);
    }

    public static List<DeviceDefinitionChangedEvent> Capture(IDeviceRealtimeNotifier notifier)
    {
        var captured = new List<DeviceDefinitionChangedEvent>();
        notifier.NotifyDeviceDefinitionChangedAsync(Arg.Do<DeviceDefinitionChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return captured;
    }

    public static async Task ShouldEqualRestAsync(this DeviceDefinitionChangedEvent definition, ReeveDbContext db, ISystemClock clock)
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
        var devices = new DeviceService(
            db, clock, TestPluginInstanceManagers.Build(), Substitute.For<IDeviceRealtimeNotifier>(), TestDomainMetrics.Create(),
            TestCommandLogs.For(db), authorizationService: authorization, currentUserAccessor: accessor, accessContexts: accessContexts,
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: NullLogger<DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), liveStates: new FakeLiveDeviceStates(), pluginConfig: PluginViews.Over(db));
        var physical = new PhysicalDeviceService(
            db, clock, accessor, authorization, accessContexts, TestPluginInstanceManagers.Build(), TestSessionLoss.None(),
            new FakeLiveDeviceStates(),
            PluginViews.Over(db));

        var device = await devices.GetTypedDeviceAsync(user.Id, definition.DeviceId);
        definition.DeviceType.Should().Be(device.DeviceType);
        Json(definition.AvailabilityDescriptor).Should().Be(Json(device.AvailabilityDescriptor));
        var sourceIds = await db.DeviceSources.Where(source => EF.Property<Guid>(source, "LogicalDeviceId") == definition.DeviceId)
            .Select(source => source.Id).ToListAsync();
        definition.Sources.Select(source => source.DeviceSourceId).Should().BeEquivalentTo(sourceIds);
        foreach (var source in definition.Sources)
        {
            var detail = await physical.GetPhysicalDeviceAsync(user.Id, source.DeviceSourceId);
            source.DeviceType.Should().Be(detail.DeviceType);
            Json(source.AvailabilityDescriptor).Should().Be(Json(detail.AvailabilityDescriptor));
        }
    }

    private static string Json(CapabilityAvailabilityDescriptor? descriptor) =>
        JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options);
}
