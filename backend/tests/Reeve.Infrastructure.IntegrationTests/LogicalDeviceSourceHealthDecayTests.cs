using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class LogicalDeviceSourceHealthDecayTests
{
    private readonly DateTimeOffset _now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly TestClock _clock;
    private readonly ICurrentUserAccessor _currentUserAccessor = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService _authorizationService = Substitute.For<IAuthorizationService>();

    public LogicalDeviceSourceHealthDecayTests()
    {
        _clock = new TestClock(_now);
        _currentUserAccessor.UserId.Returns(Guid.NewGuid());
        _currentUserAccessor.Principal.Returns((ClaimsPrincipal?)null);
        _authorizationService.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], true, true, "RolePermissions", null)));
    }

    private LogicalDeviceService CreateService(ReeveDbContext dbContext)
        => new(
            dbContext,
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            _clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            _currentUserAccessor,
            _authorizationService,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(dbContext), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());

    [Fact]
    public async Task GetByIdAsync_presents_Degraded_for_a_sensor_whose_last_state_observation_is_older_than_its_label_window()
    {
        var id = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_presents_Degraded_for_a_sensor_whose_last_state_observation_is_older_than_its_label_window));
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, id, "ext-stale", "Probe", "Sensor", null, DeviceAvailability.Online, _now);
        var sourceId = device.Sources.Single().Id;
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, _now.AddHours(-3), _now.AddHours(-3)));
        await dbContext.SaveChangesAsync();

        var dto = await CreateService(dbContext).GetByIdAsync(id);

        dto.Sources.Should().ContainSingle()
            .Which.Health.Should().Be(ContractSourceHealth.Degraded,
                "a sensor silent past its label window must not present a confident Online, matching the device-detail 'stale' label");
    }

    [Fact]
    public async Task GetByIdAsync_keeps_an_actuator_Online_however_old_its_last_state_observation_is()
    {
        var id = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_keeps_an_actuator_Online_however_old_its_last_state_observation_is));
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, id, "ext-quiet", "Bulb", "Light", null, DeviceAvailability.Online, _now);
        var sourceId = device.Sources.Single().Id;
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, _now.AddHours(-3), _now.AddHours(-3)));
        await dbContext.SaveChangesAsync();

        var dto = await CreateService(dbContext).GetByIdAsync(id);

        dto.Sources.Should().ContainSingle()
            .Which.Health.Should().Be(ContractSourceHealth.Online,
                "an online actuator has no silence window, so its last-seen age cannot degrade it");
    }

    [Fact]
    public async Task GetByIdAsync_keeps_Online_when_state_is_fresh_even_if_the_source_row_is_old()
    {
        var id = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_keeps_Online_when_state_is_fresh_even_if_the_source_row_is_old));
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, id, "ext-live", "Bulb", "Light", null, DeviceAvailability.Online, _now.AddHours(-3));
        var sourceId = device.Sources.Single().Id;
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, _now, _now));
        await dbContext.SaveChangesAsync();

        var dto = await CreateService(dbContext).GetByIdAsync(id);

        dto.Sources.Should().ContainSingle()
            .Which.Health.Should().Be(ContractSourceHealth.Online,
                "a device whose last state is fresh is healthy even though its source health row was written hours ago");
    }

    [Fact]
    public async Task GetByIdAsync_leaves_an_explicitly_offline_source_offline()
    {
        var id = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_leaves_an_explicitly_offline_source_offline));
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, id, "ext-off", "Bulb", "Light", null, DeviceAvailability.Offline, _now);
        var sourceId = device.Sources.Single().Id;
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, _now, _now));
        await dbContext.SaveChangesAsync();

        var dto = await CreateService(dbContext).GetByIdAsync(id);

        dto.Sources.Should().ContainSingle()
            .Which.Health.Should().Be(ContractSourceHealth.Offline);
    }
}
