using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Helpers;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class LogicalDeviceNameFollowingTests
{
    private readonly DateTimeOffset _now = new(2026, 9, 23, 12, 0, 0, TimeSpan.Zero);
    private readonly TestClock _clock;
    private readonly Guid _pluginInstanceId = Guid.NewGuid();
    private readonly IHelperDeviceRenameHandler _helperRenames = Substitute.For<IHelperDeviceRenameHandler>();
    private readonly DeviceNameChangeInterceptor _nameChanges;
    private readonly ICurrentUserAccessor _currentUserAccessor = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService _authorizationService = Substitute.For<IAuthorizationService>();

    public LogicalDeviceNameFollowingTests()
    {
        _clock = new TestClock(_now);
        _nameChanges = new DeviceNameChangeInterceptor(() => _helperRenames,
            NullLogger<DeviceNameChangeInterceptor>.Instance);
        _currentUserAccessor.UserId.Returns(Guid.NewGuid());
        _currentUserAccessor.Principal.Returns((ClaimsPrincipal?)null);
        _authorizationService.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], true, true, "RolePermissions", null)));
        _authorizationService.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { "devices.view", "devices.control", "devices.manage" }));
    }

    [Fact]
    public async Task A_never_renamed_device_takes_the_name_a_later_discovery_reports()
    {
        var dbName = nameof(A_never_renamed_device_takes_the_name_a_later_discovery_reports);
        using var dbContext = TestDbContextFactory.Create(dbName, interceptors: [_nameChanges]);
        dbContext.SeedPluginInstance(_pluginInstanceId);

        var created = await DiscoverAsync(dbContext, "bridge-endpoint-3", "Reeve");
        _clock.UtcNow = _now.AddMinutes(5);
        await DiscoverAsync(dbContext, "bridge-endpoint-3", "Kitchen lamp");

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var device = await fresh.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == created.LogicalDeviceId);
        device.FriendlyName.Should().Be("Kitchen lamp");
        _helperRenames.Received(1).OnDeviceRenamed("Reeve", "Kitchen lamp");
    }

    [Fact]
    public async Task A_rename_through_the_device_service_survives_later_discoveries()
    {
        var dbName = nameof(A_rename_through_the_device_service_survives_later_discoveries);
        using var dbContext = TestDbContextFactory.Create(dbName);
        dbContext.SeedPluginInstance(_pluginInstanceId);

        var created = await DiscoverAsync(dbContext, "bridge-endpoint-3", "Reeve");
        _clock.UtcNow = _now.AddMinutes(1);
        await CreateLogicalDeviceService(dbContext).RenameAsync(created.LogicalDeviceId, "Hall light");
        _clock.UtcNow = _now.AddMinutes(5);
        await DiscoverAsync(dbContext, "bridge-endpoint-3", "Kitchen lamp");

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var device = await fresh.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == created.LogicalDeviceId);
        device.FriendlyName.Should().Be("Hall light");
        device.IsFriendlyNameUserSet.Should().BeTrue("the pin has to survive a reload, not just the tracked instance");
    }

    [Theory]
    [InlineData("a4:c1:38:00:11:22", false)]
    [InlineData("ble/a4c138001122", true)]
    public async Task A_discovery_without_a_real_name_leaves_a_following_device_named(string name, bool isFallback)
    {
        var dbName = nameof(A_discovery_without_a_real_name_leaves_a_following_device_named) + (isFallback ? "_fallback" : "_address");
        using var dbContext = TestDbContextFactory.Create(dbName, interceptors: [_nameChanges]);
        dbContext.SeedPluginInstance(_pluginInstanceId);

        var created = await DiscoverAsync(dbContext, "a4:c1:38:00:11:22", "Kitchen thermometer", sourceKey: "ble/a4c138001122");
        _clock.UtcNow = _now.AddMinutes(5);
        await DiscoverAsync(dbContext, "a4:c1:38:00:11:22", name, sourceKey: "ble/a4c138001122", isFallback: isFallback);

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await fresh.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == created.LogicalDeviceId))
            .FriendlyName.Should().Be("Kitchen thermometer");
        (await fresh.DeviceSources.AsNoTracking().SingleAsync(s => s.Id == created.DeviceSourceId))
            .ReportedName.Should().Be("Kitchen thermometer");
        _helperRenames.DidNotReceiveWithAnyArgs().OnDeviceRenamed(default, default);
    }

    [Fact]
    public async Task A_name_that_is_also_the_source_key_is_a_real_name()
    {
        var dbName = nameof(A_name_that_is_also_the_source_key_is_a_real_name);
        using var dbContext = TestDbContextFactory.Create(dbName);
        dbContext.SeedPluginInstance(_pluginInstanceId);

        var created = await DiscoverAsync(dbContext, "0x00124b0022aa0001", "kitchen_lamp", sourceKey: "kitchen_lamp");
        _clock.UtcNow = _now.AddMinutes(5);
        await DiscoverAsync(dbContext, "0x00124b0022aa0001", "hall_lamp", sourceKey: "hall_lamp");

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await fresh.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == created.LogicalDeviceId))
            .FriendlyName.Should().Be("hall_lamp");
    }

    [Fact]
    public async Task A_promoted_source_names_a_never_renamed_device_at_the_next_discovery_and_wakes_its_helpers()
    {
        var dbName = nameof(A_promoted_source_names_a_never_renamed_device_at_the_next_discovery_and_wakes_its_helpers);
        using var dbContext = TestDbContextFactory.Create(dbName, interceptors: [_nameChanges]);
        dbContext.SeedPluginInstance(_pluginInstanceId);
        var primary = await DiscoverAsync(dbContext, "hue-ceiling", "Hue ceiling");
        var standby = await DiscoverAsync(dbContext, "zigbee-ceiling", "Zigbee ceiling");
        _clock.UtcNow = _now.AddMinutes(1);
        var logicalDevices = CreateLogicalDeviceService(dbContext);
        await logicalDevices.MergeAsync(primary.LogicalDeviceId, standby.LogicalDeviceId);

        _clock.UtcNow = _now.AddMinutes(2);
        await logicalDevices.PromotePrimaryAsync(primary.LogicalDeviceId, standby.DeviceSourceId);
        _clock.UtcNow = _now.AddMinutes(3);
        await DiscoverAsync(dbContext, "hue-ceiling", "Hue ceiling");

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await fresh.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == primary.LogicalDeviceId))
            .FriendlyName.Should().Be("Zigbee ceiling");
        _helperRenames.Received(1).OnDeviceRenamed("Hue ceiling", "Zigbee ceiling");
    }

    private Task<PluginDeviceRuntimeResolution> DiscoverAsync(
        ReeveDbContext dbContext, string externalId, string reportedName, string? sourceKey = null, bool isFallback = false) =>
        new PluginDeviceRuntimeService(
                dbContext, _clock, new NoOpLogicalDeviceRealtimeNotifier(), new NoOpDeviceRealtimeNotifier(),
                NullLogger<PluginDeviceRuntimeService>.Instance, IngestViewCaching.Standalone(_clock), new FakeLiveDeviceStates())
            .SyncDiscoveredDeviceAsync(
                new PluginDeviceRuntimeDiscoveryRequest(_pluginInstanceId, externalId, sourceKey ?? externalId, "Light", reportedName, null)
                {
                    FriendlyNameIsFallback = isFallback,
                },
                Array.Empty<DeviceCapabilityDto>(),
                SourceHealth.Online);

    private LogicalDeviceService CreateLogicalDeviceService(ReeveDbContext dbContext) =>
        new(
            dbContext,
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            _clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            _currentUserAccessor,
            _authorizationService,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(dbContext), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());
}
