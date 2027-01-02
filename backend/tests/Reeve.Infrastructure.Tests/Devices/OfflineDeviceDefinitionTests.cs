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
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class OfflineDeviceDefinitionTests : IDisposable
{
    private const string IsOn = "light.isOn";
    private const string Brightness = "light.brightness";
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly IDeviceRealtimeNotifier notifier = Substitute.For<IDeviceRealtimeNotifier>();
    private readonly List<DeviceDefinitionChangedEvent> sent = [];
    private readonly ServiceProvider provider;
    private readonly Guid userId = Guid.NewGuid();

    public OfflineDeviceDefinitionTests()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddSingleton(notifier);
        provider = services.BuildServiceProvider();
        notifier.When(target => target.NotifyDeviceDefinitionChangedAsync(
                Arg.Any<DeviceDefinitionChangedEvent>(), Arg.Any<CancellationToken>()))
            .Do(call => sent.Add(call.Arg<DeviceDefinitionChangedEvent>()));
    }

    public void Dispose() => provider.Dispose();

    [Fact]
    public async Task A_device_whose_only_source_is_offline_keeps_its_definition_and_has_no_values()
    {
        var source = Source("only");
        var device = Lamp(source);
        device.RecordSourceHealth(source.Id, SourceHealth.Offline, Now);
        await SeedAsync(device, Declaring(source, Now, IsOn));

        var shown = await ReadAsync(device.Id);

        shown.Keys.Should().Equal(IsOn);
        shown.Detail.Availability.Should().Be(nameof(DeviceAvailability.Offline));
        shown.Detail.CanonicalState.Should().BeNull();
        shown.Summary.CanonicalState.Should().BeNull();
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task With_every_source_offline_the_best_priority_describes_the_device_whenever_it_was_heard(
        int mainHeardAfterMinutes, int backupHeardAfterMinutes)
    {
        var main = Source("main");
        var backup = Source("backup");
        var device = Lamp(main);
        device.AttachSource(backup, Now);
        device.RecordSourceHealth(main.Id, SourceHealth.Offline, Now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Offline, Now);
        await SeedAsync(
            device,
            Declaring(main, Now.AddMinutes(mainHeardAfterMinutes), IsOn),
            Declaring(backup, Now.AddMinutes(backupHeardAfterMinutes), Brightness));

        var shown = await ReadAsync(device.Id);

        shown.Keys.Should().Equal(IsOn);
    }

    [Fact]
    public async Task A_cached_view_agrees_with_the_list_and_the_definition_when_a_later_report_time_is_stored_afterwards()
    {
        var richer = Source("c");
        var other = Source("d");
        var device = Lamp(richer);
        device.AttachSource(other, Now);
        await SeedAsync(device, Declaring(richer, Now, IsOn, Brightness), Declaring(other, Now, IsOn));
        await ChangeHealthAsync(device.Id, richer.Id, SourceHealth.Offline);
        await ChangeHealthAsync(device.Id, other.Id, SourceHealth.Offline);
        await ChangeHealthAsync(device.Id, richer.Id, SourceHealth.Online);
        await ChangeHealthAsync(device.Id, richer.Id, SourceHealth.Offline);
        var cached = await LoadViewAsync(device.Id);

        await StoreReportTimeAsync(other.Id, Now.AddHours(1));
        var shown = await ReadAsync(device.Id);

        shown.Keys.Should().Equal(IsOn, Brightness);
        KeysOf(cached.OutboundDescriptor).Should().Equal(shown.Keys);
    }

    [Fact]
    public async Task Reordering_the_sources_of_an_offline_device_announces_the_definition_it_now_has()
    {
        var main = Source("main");
        var backup = Source("backup");
        var device = Lamp(main);
        device.AttachSource(backup, Now);
        device.RecordSourceHealth(main.Id, SourceHealth.Offline, Now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Offline, Now);
        await SeedAsync(device, Declaring(main, Now, IsOn), Declaring(backup, Now, Brightness));
        var definitions = new RecordingDefinitionAnnouncer();

        await using var scope = provider.CreateAsyncScope();
        await Manager(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), definitions)
            .ReorderPrioritiesAsync(device.Id, [backup.Id, main.Id]);

        definitions.Announced.Should().Equal(device.Id);
        (await ReadAsync(device.Id)).Keys.Should().Equal(Brightness);
    }

    [Fact]
    public async Task A_source_that_declared_nothing_does_not_hide_what_another_declared()
    {
        var main = Source("main");
        var backup = Source("backup");
        var device = Lamp(main);
        device.AttachSource(backup, Now);
        device.RecordSourceHealth(main.Id, SourceHealth.Offline, Now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Offline, Now);
        await SeedAsync(
            device,
            Declaring(main, Now, IsOn),
            new DeviceCurrentState(backup.Id, null, Now.AddHours(1), Now.AddHours(1)));

        var shown = await ReadAsync(device.Id);

        shown.Keys.Should().Equal(IsOn);
    }

    [Fact]
    public async Task A_source_that_is_back_online_describes_the_device_although_another_was_heard_later()
    {
        var main = Source("main");
        var backup = Source("backup");
        var device = Lamp(main);
        device.AttachSource(backup, Now);
        device.RecordSourceHealth(main.Id, SourceHealth.Online, Now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Offline, Now);
        await SeedAsync(device, Declaring(main, Now, IsOn), Declaring(backup, Now.AddHours(1), Brightness));

        var shown = await ReadAsync(device.Id);

        shown.Keys.Should().Equal(IsOn);
        shown.Detail.Availability.Should().Be(nameof(DeviceAvailability.Online));
    }

    [Fact]
    public async Task A_device_that_never_declared_anything_has_no_definition()
    {
        var source = Source("bare");
        var device = Lamp(source);
        device.RecordSourceHealth(source.Id, SourceHealth.Offline, Now);
        await SeedAsync(device, new DeviceCurrentState(source.Id, null, Now, Now));

        await Announcer().AnnounceAsync([device.Id]);
        var detail = await ReadWithAsync(service => service.GetTypedDeviceAsync(userId, device.Id));
        var list = await ReadWithAsync(service => service.GetTypedDevicesAsync(userId));

        sent.Should().ContainSingle().Which.AvailabilityDescriptor.Should().BeNull();
        detail.AvailabilityDescriptor.Should().BeNull();
        list.Should().ContainSingle().Which.AvailabilityDescriptor.Should().BeNull();
    }

    private async Task<Shown> ReadAsync(Guid deviceId)
    {
        await Announcer().AnnounceAsync([deviceId]);
        var detail = await ReadWithAsync(service => service.GetTypedDeviceAsync(userId, deviceId));
        var summary = (await ReadWithAsync(service => service.GetTypedDevicesAsync(userId))).Single();
        var announced = KeysOf(sent[^1].AvailabilityDescriptor);
        KeysOf(detail.AvailabilityDescriptor).Should().Equal(announced);
        KeysOf(summary.AvailabilityDescriptor).Should().Equal(announced);
        return new Shown(announced, detail, summary);
    }

    private static string[] KeysOf(CapabilityAvailabilityDescriptor? descriptor) =>
        [.. descriptor!.Capabilities.Select(capability => capability.Key)];

    private async Task<T> ReadWithAsync<T>(Func<DeviceService, Task<T>> read)
    {
        await using var scope = provider.CreateAsyncScope();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        return await read(TestDeviceServices.Create(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), clock, accessor: accessor));
    }

    private LogicalDeviceService Manager(ReeveDbContext db, RecordingDefinitionAnnouncer definitions)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(userId);
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var authz = Substitute.For<IAuthorizationService>();
        authz.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>()).Returns([PermissionCodes.DevicesManage]);
        authz.GetEffectiveDeviceAccessAsync(userId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), true, true, "RolePermissions", null));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new LogicalDeviceService(
            db, Substitute.For<IDeviceModelGate>(), Substitute.For<IDeviceModelJobSignal>(), clock,
            NullLogger<LogicalDeviceService>.Instance, accessor, authz, Substitute.For<IDeviceModelAlerts>(),
            Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Substitute.For<ISourceRemovalNotifier>(),
            Substitute.For<IWorkflowDraftRewriter>(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(),
            definitions, PluginViews.Over(db));
    }

    private async Task ChangeHealthAsync(Guid deviceId, Guid sourceId, SourceHealth health)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == deviceId);
        device.RecordSourceHealth(sourceId, health, Now);
        await db.SaveChangesAsync();
    }

    private async Task StoreReportTimeAsync(Guid sourceId, DateTimeOffset capturedAt)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var state = await db.DeviceCurrentStates.SingleAsync(item => item.DeviceSourceId == sourceId);
        db.Entry(state).Property(item => item.CapturedAtUtc).CurrentValue = capturedAt;
        await db.SaveChangesAsync();
    }

    private async Task<DeviceIngestView> LoadViewAsync(Guid deviceId)
    {
        await using var scope = provider.CreateAsyncScope();
        var view = await DeviceIngestView.LoadAsync(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), deviceId, CancellationToken.None);
        return view!;
    }

    private DeviceDefinitionAnnouncer Announcer() =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<DeviceDefinitionAnnouncer>.Instance);

    private static DeviceSource Source(string externalId) => new(Guid.NewGuid(), externalId, "Light", "1.0", Now);

    private static LogicalDevice Lamp(DeviceSource source) => new(Guid.NewGuid(), "Light", "Lamp", null, source, Now);

    private async Task SeedAsync(LogicalDevice device, params DeviceCurrentState[] states)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var roleId = Guid.NewGuid();
        var permissionId = Guid.NewGuid();
        db.Users.Add(new User(userId, $"user-{userId:N}", "Viewer", null, UserStatus.Active, false));
        db.Roles.Add(new Role(roleId, $"role-{roleId:N}", "viewer", false));
        db.Permissions.Add(new Permission(permissionId, PermissionCodes.DevicesView, PermissionCodes.DevicesView, "test", false));
        db.RolePermissions.Add(new RolePermission(roleId, permissionId));
        db.UserRoles.Add(new UserRole(userId, roleId, Now));
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.AddRange(states);
        await db.SaveChangesAsync();
    }

    private static DeviceCurrentState Declaring(DeviceSource source, DateTimeOffset heard, params string[] keys) =>
        new(source.Id, null, heard, heard, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
            new CapabilityAvailabilityDescriptor(DeviceType.Light,
                [.. keys.Select(key => new CapabilityAvailability(key, CapabilityKind.Toggle, true, key))]),
            CapabilityDescriptorSerialization.Options));

    private sealed record Shown(string[] Keys, TypedDeviceDetailResponse Detail, TypedDeviceSummaryResponse Summary);
}
