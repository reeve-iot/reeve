using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class PhysicalDeviceServiceTests
{
    private readonly DateTimeOffset _now = new(2026, 8, 16, 12, 0, 0, TimeSpan.Zero);
    private readonly TestClock _clock;
    private readonly Guid _userId = Guid.NewGuid();
    private readonly ICurrentUserAccessor _currentUserAccessor = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService _authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager _plugins = Substitute.For<IPluginInstanceManager>();
    private readonly ISourceRemovalNotifier _sourceRemovals = Substitute.For<ISourceRemovalNotifier>();

    private readonly ILogicalDeviceRealtimeNotifier _notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();

    public PhysicalDeviceServiceTests()
    {
        _clock = new TestClock(_now);
        _currentUserAccessor.UserId.Returns(_userId);
        _currentUserAccessor.Principal.Returns((ClaimsPrincipal?)null);
        _authorizationService.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], true, true, "RolePermissions", null)));
        _authorizationService.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.manage"]));
    }

    [Fact]
    public async Task List_returns_one_row_per_source_each_with_its_own_state()
    {
        var dbName = nameof(List_returns_one_row_per_source_each_with_its_own_state);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);

        var deviceId = Guid.NewGuid();
        var (active, standby) = SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();

        var service = CreateReadService(dbContext);

        var rows = await service.GetPhysicalDevicesAsync(_userId);

        rows.Should().HaveCount(2, "each DeviceSource is its own physical device");
        rows.Select(r => r.DeviceSourceId).Should().BeEquivalentTo(new[] { active, standby });
        rows.Select(r => r.ExternalId).Should().BeEquivalentTo(new[] { "ext-active", "ext-standby" });
        rows.Should().NotBeEmpty().And.OnlyContain(r => r.LogicalDeviceId == deviceId);

        var activeRow = rows.Single(r => r.DeviceSourceId == active);
        var standbyRow = rows.Single(r => r.DeviceSourceId == standby);
        activeRow.IsActiveSource.Should().BeTrue();
        standbyRow.IsActiveSource.Should().BeFalse();

        activeRow.LogicalDeviceDisplayName.Should().Be("Kitchen light");
        standbyRow.LogicalDeviceDisplayName.Should().Be("Kitchen light");
        activeRow.DisplayName.Should().Be("ext-active", "the row's own name is the SOURCE's, and differs");
        standbyRow.DisplayName.Should().Be("ext-standby", "the row's own name is the SOURCE's, and differs");

        activeRow.CanonicalState.Should().NotBeNull();
        activeRow.CanonicalState!["light.brightness"]!.Number.Should().Be(10);
        standbyRow.CanonicalState.Should().NotBeNull();
        standbyRow.CanonicalState!["light.brightness"]!.Number.Should().Be(90);
    }

    [Fact]
    public async Task Summary_and_detail_report_the_state_rows_last_report_as_last_seen_not_the_source_rows_stamp()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Summary_and_detail_report_the_state_rows_last_report_as_last_seen_not_the_source_rows_stamp));
        await SeedViewerAsync(dbContext);
        var rowStamp = _now.AddDays(-1);
        var reportedAt = _now.AddMinutes(-1);
        var source = new DeviceSource(Guid.NewGuid(), "ext-live", "Light", "v1", rowStamp);
        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Hall light", null, source, rowStamp));
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, reportedAt, reportedAt));
        await dbContext.SaveChangesAsync();
        var service = CreateReadService(dbContext);

        var summary = (await service.GetPhysicalDevicesAsync(_userId)).Single();
        var detail = await service.GetPhysicalDeviceAsync(_userId, source.Id);

        summary.LastSeenAtUtc.Should().Be(reportedAt, "a device that reports reads as seen just now");
        detail.LastSeenAtUtc.Should().Be(reportedAt);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Detail_offers_redescription_only_when_the_running_plugin_supports_it(bool pluginSupports, bool expected)
    {
        var dbName = $"{nameof(Detail_offers_redescription_only_when_the_running_plugin_supports_it)}-{pluginSupports}";
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);
        var (_, standby) = SeedTwoSourceLight(dbContext, Guid.NewGuid(), activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        var plugin = Substitute.For<Reeve.PluginAbstractions.IInputPlugin>();
        plugin.SupportsRedescribe.Returns(pluginSupports);
        _plugins.GetInputPlugin(Arg.Any<Guid>()).Returns(plugin);

        var detail = await CreateReadService(dbContext).GetPhysicalDeviceAsync(_userId, standby);

        detail.SupportsRedescribe.Should().Be(expected);
    }

    [Fact]
    public async Task Detail_does_not_offer_redescription_when_this_replica_runs_no_plugin_for_the_source()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Detail_does_not_offer_redescription_when_this_replica_runs_no_plugin_for_the_source));
        await SeedViewerAsync(dbContext);
        var (_, standby) = SeedTwoSourceLight(dbContext, Guid.NewGuid(), activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        _plugins.GetInputPlugin(Arg.Any<Guid>()).Returns((Reeve.PluginAbstractions.IInputPlugin?)null);

        var detail = await CreateReadService(dbContext).GetPhysicalDeviceAsync(_userId, standby);

        detail.SupportsRedescribe.Should().BeFalse();
    }

    [Fact]
    public async Task Detail_of_a_non_active_source_reports_that_source()
    {
        var dbName = nameof(Detail_of_a_non_active_source_reports_that_source);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);

        var deviceId = Guid.NewGuid();
        var (_, standby) = SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        var aggregate = dbContext.LogicalDevices.Local.Single(d => d.Id == deviceId);
        aggregate.RecordSourceHealth(standby, Reeve.Domain.Entities.SourceHealth.Degraded, _now);
        await dbContext.SaveChangesAsync();

        var service = CreateReadService(dbContext);

        var detail = await service.GetPhysicalDeviceAsync(_userId, standby);

        detail.DeviceSourceId.Should().Be(standby);
        detail.ExternalId.Should().Be("ext-standby");
        detail.Health.Should().Be("Degraded");
        detail.IsActiveSource.Should().BeFalse();
        detail.LogicalDeviceId.Should().Be(deviceId);
        detail.CanonicalState!["light.brightness"]!.Number.Should().Be(90);
    }

    [Fact]
    public async Task Detail_of_an_inaccessible_source_is_not_found()
    {
        var dbName = nameof(Detail_of_an_inaccessible_source_is_not_found);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);

        var deviceId = Guid.NewGuid();
        var (_, standby) = SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(_userId, deviceId, DeviceAccessOverrideMode.Hidden, _now));
        await dbContext.SaveChangesAsync();

        var service = CreateReadService(dbContext);

        var act = () => service.GetPhysicalDeviceAsync(_userId, standby);

        await act.Should().ThrowAsync<DeviceNotFoundException>();
        await act.Should().NotThrowAsync<DeviceAccessDeniedException>();

        var listService = CreateReadService(dbContext);
        (await listService.GetPhysicalDevicesAsync(_userId)).Should().BeEmpty();
    }

    [Fact]
    public async Task RemoveSourceAsync_on_one_of_two_keeps_the_device_and_the_sibling()
    {
        var dbName = nameof(RemoveSourceAsync_on_one_of_two_keeps_the_device_and_the_sibling);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);

        var deviceId = Guid.NewGuid();
        var (keep, remove) = SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);

        var sceneId = Guid.NewGuid();
        var scene = new Scene(sceneId, "Evening", null, null, null, true, _userId, _now);
        var actionId = Guid.NewGuid();
        scene.AddDeviceAction(new SceneDeviceAction(actionId, sceneId, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", _now));
        dbContext.Scenes.Add(scene);

        var helperId = Guid.NewGuid();
        dbContext.Helpers.Add(new Helper(helperId, HelperType.Boolean, "lamp_flag", "Lamp flag", "false", "{}", deviceId, _userId, _now));

        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(_userId, deviceId, DeviceAccessOverrideMode.ViewOnly, _now));
        await dbContext.SaveChangesAsync();

        var service = CreateWriteService(dbContext);

        var response = await service.RemoveSourceAsync(remove);

        response.RemovedSourceId.Should().Be(remove);
        response.RemovedLogicalDeviceId.Should().BeNull("the device survives when a sibling source remains");

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.DeviceSources.AnyAsync(s => s.Id == remove)).Should().BeFalse();
        (await freshContext.DeviceCurrentStates.AnyAsync(s => s.DeviceSourceId == remove)).Should().BeFalse();
        (await freshContext.LogicalDevices.AnyAsync(d => d.Id == deviceId)).Should().BeTrue();
        (await freshContext.DeviceSources.AnyAsync(s => s.Id == keep)).Should().BeTrue();
        (await freshContext.DeviceCurrentStates.AnyAsync(s => s.DeviceSourceId == keep)).Should().BeTrue();
        (await freshContext.SceneDeviceActions.AnyAsync(a => a.Id == actionId)).Should().BeTrue();
        (await freshContext.Helpers.AnyAsync(h => h.Id == helperId)).Should().BeTrue();
        (await freshContext.DeviceAccessOverrides.AnyAsync(o => o.UserId == _userId && o.LogicalDeviceId == deviceId)).Should().BeTrue();
    }

    [Fact]
    public async Task RemoveSourceAsync_on_the_only_source_removes_the_logical_device()
    {
        var dbName = nameof(RemoveSourceAsync_on_the_only_source_removes_the_logical_device);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);

        var deviceId = Guid.NewGuid();
        var source = NewSource("ext-only");
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Hallway", null, source, _now));
        await dbContext.SaveChangesAsync();

        var service = CreateWriteService(dbContext);

        var response = await service.RemoveSourceAsync(source.Id);

        response.RemovedSourceId.Should().Be(source.Id);
        response.RemovedLogicalDeviceId.Should().Be(deviceId);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.LogicalDevices.AnyAsync(d => d.Id == deviceId)).Should().BeFalse();
        (await freshContext.DeviceSources.AnyAsync(s => s.Id == source.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task RemoveSourceAsync_tells_the_notifier_of_the_removed_source_once_the_removal_has_committed()
    {
        var dbName = nameof(RemoveSourceAsync_tells_the_notifier_of_the_removed_source_once_the_removal_has_committed);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);
        var (_, remove) = SeedTwoSourceLight(dbContext, Guid.NewGuid(), activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        var instanceId = (await dbContext.DeviceSources.SingleAsync(s => s.Id == remove)).PluginInstanceId;
        var rowStillThereWhenTold = true;
        _sourceRemovals.When(n => n.Notify(Arg.Any<IReadOnlyCollection<RemovedDeviceSource>>(), Arg.Any<Guid?>()))
            .Do(_ =>
            {
                using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
                rowStillThereWhenTold = fresh.DeviceSources.Any(s => s.Id == remove);
            });

        await CreateWriteService(dbContext).RemoveSourceAsync(remove);

        _sourceRemovals.Received(1).Notify(
            Arg.Is<IReadOnlyCollection<RemovedDeviceSource>>(removed =>
                removed.Count == 1 && removed.Single() == new RemovedDeviceSource(instanceId, "ext-standby")),
            _userId);
        rowStillThereWhenTold.Should().BeFalse("a plugin told before the commit could act on a removal that then rolls back");
    }

    [Fact]
    public async Task RemoveSourceAsync_on_a_device_without_an_active_source_announces_its_definition()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(RemoveSourceAsync_on_a_device_without_an_active_source_announces_its_definition));
        await SeedViewerAsync(dbContext);
        var deviceId = Guid.NewGuid();
        var (main, backup) = SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        var device = dbContext.LogicalDevices.Local.Single(d => d.Id == deviceId);
        device.RecordSourceHealth(main, Reeve.Domain.Entities.SourceHealth.Offline, _now);
        device.RecordSourceHealth(backup, Reeve.Domain.Entities.SourceHealth.Offline, _now);
        await dbContext.SaveChangesAsync();
        var definitions = new RecordingDefinitionAnnouncer();

        await CreateWriteService(dbContext, definitions: definitions).RemoveSourceAsync(backup);

        definitions.Announced.Should().Equal(deviceId);
    }

    [Fact]
    public async Task RemoveSourceAsync_of_the_only_source_tells_the_notifier_too()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(RemoveSourceAsync_of_the_only_source_tells_the_notifier_too));
        await SeedViewerAsync(dbContext);
        var only = NewSource("ext-only");
        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Hallway", null, only, _now));
        await dbContext.SaveChangesAsync();

        await CreateWriteService(dbContext).RemoveSourceAsync(only.Id);

        _sourceRemovals.Received(1).Notify(
            Arg.Is<IReadOnlyCollection<RemovedDeviceSource>>(removed => removed.Single() == new RemovedDeviceSource(only.PluginInstanceId, "ext-only")),
            _userId);
    }

    [Fact]
    public async Task RemoveSourceAsync_of_an_unknown_source_tells_nobody()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(RemoveSourceAsync_of_an_unknown_source_tells_nobody));
        await SeedViewerAsync(dbContext);

        var act = () => CreateWriteService(dbContext).RemoveSourceAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<DeviceSourceNotFoundException>();
        _sourceRemovals.DidNotReceiveWithAnyArgs().Notify(default!, default);
    }

    [Fact]
    public async Task RemoveAsync_tells_the_notifier_of_every_source_of_the_device_in_one_batch()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(RemoveAsync_tells_the_notifier_of_every_source_of_the_device_in_one_batch));
        await SeedViewerAsync(dbContext);
        var deviceId = Guid.NewGuid();
        SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        var expected = (await dbContext.DeviceSources.AsNoTracking().ToListAsync())
            .Select(s => new RemovedDeviceSource(s.PluginInstanceId, s.ExternalId)).ToList();

        await CreateWriteService(dbContext).RemoveAsync(deviceId);

        _sourceRemovals.Received(1).Notify(
            Arg.Is<IReadOnlyCollection<RemovedDeviceSource>>(removed => removed.OrderBy(r => r.ExternalId).SequenceEqual(expected.OrderBy(r => r.ExternalId))),
            _userId);
    }

    [Fact]
    public async Task RemoveSourceAsync_that_fails_before_it_commits_tells_nobody()
    {
        var dbName = nameof(RemoveSourceAsync_that_fails_before_it_commits_tells_nobody);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);
        var (_, remove) = SeedTwoSourceLight(dbContext, Guid.NewGuid(), activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        var gate = Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>();
        gate.RecordSourceRemovedInTransactionAsync(default, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("the model record failed"));

        var act = () => CreateWriteService(dbContext, modelGate: gate).RemoveSourceAsync(remove);

        await act.Should().ThrowAsync<InvalidOperationException>();
        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await fresh.DeviceSources.AnyAsync(s => s.Id == remove)).Should().BeTrue("the removal rolled back");
        _sourceRemovals.DidNotReceiveWithAnyArgs().Notify(default!, default);
    }

    [Fact]
    public async Task RemoveAsync_that_fails_before_it_commits_tells_nobody()
    {
        var dbName = nameof(RemoveAsync_that_fails_before_it_commits_tells_nobody);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);
        var deviceId = Guid.NewGuid();
        SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        var gate = Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>();
        gate.LockForModelChangeAsync(default!, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("the lock failed"));

        var act = () => CreateWriteService(dbContext, modelGate: gate).RemoveAsync(deviceId);

        await act.Should().ThrowAsync<InvalidOperationException>();
        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await fresh.LogicalDevices.AnyAsync(d => d.Id == deviceId)).Should().BeTrue("the removal rolled back");
        _sourceRemovals.DidNotReceiveWithAnyArgs().Notify(default!, default);
    }

    [Fact]
    public async Task Removal_notices_of_a_device_cover_all_its_sources_once_per_plugin_and_text()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Removal_notices_of_a_device_cover_all_its_sources_once_per_plugin_and_text));
        await SeedViewerAsync(dbContext);
        var (matter, matterToo, zigbee, silent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        dbContext.PluginInstances.Add(new PluginInstance(matter, "matter", "Matter", true, _now));
        dbContext.PluginInstances.Add(new PluginInstance(matterToo, "matter", "Matter (garage)", true, _now));
        dbContext.PluginInstances.Add(new PluginInstance(zigbee, "zigbee", "Zigbee", true, _now));
        dbContext.PluginInstances.Add(new PluginInstance(silent, "plain", "Plain", true, _now));
        var deviceId = Guid.NewGuid();
        var first = new DeviceSource(matter, "node-7/1", "Light", "v1", _now);
        var device = new LogicalDevice(deviceId, "Light", "Kitchen light", null, first, _now);
        device.AttachSource(new DeviceSource(matter, "node-7/2", "Light", "v1", _now), _now);
        device.AttachSource(new DeviceSource(matterToo, "node-3/1", "Light", "v1", _now), _now);
        device.AttachSource(new DeviceSource(matter, "node-9/1", "Light", "v1", _now), _now);
        device.AttachSource(new DeviceSource(zigbee, "zb-1", "Light", "v1", _now), _now);
        device.AttachSource(new DeviceSource(silent, "plain-1", "Light", "v1", _now), _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();
        _sourceRemovals.DescribeAsync(Arg.Any<RemovedDeviceSource>(), Arg.Any<CancellationToken>()).Returns(call => Task.FromResult(call.Arg<RemovedDeviceSource>().ExternalId switch
        {
            "node-7/1" or "node-7/2" or "node-3/1" => "Leaves the Matter fabric.",
            "node-9/1" => "Also loses its bridge.",
            "zb-1" => "Leaves the Zigbee network.",
            _ => null,
        }));

        var notices = await CreateWriteService(dbContext).GetRemovalNoticesAsync(deviceId);

        notices.Should().BeEquivalentTo(
            [
                new SourceRemovalNoticeDto("Matter", "Leaves the Matter fabric."),
                new SourceRemovalNoticeDto("Matter", "Also loses its bridge."),
                new SourceRemovalNoticeDto("Zigbee", "Leaves the Zigbee network."),
            ],
            options => options.WithoutStrictOrdering());
        await _sourceRemovals.Received(6).DescribeAsync(Arg.Any<RemovedDeviceSource>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removal_notices_of_a_device_are_empty_when_no_plugin_has_one()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Removal_notices_of_a_device_are_empty_when_no_plugin_has_one));
        await SeedViewerAsync(dbContext);
        var deviceId = Guid.NewGuid();
        SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        _sourceRemovals.DescribeAsync(Arg.Any<RemovedDeviceSource>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>(null));

        (await CreateWriteService(dbContext).GetRemovalNoticesAsync(deviceId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Removal_notices_of_an_unknown_device_are_not_found()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Removal_notices_of_an_unknown_device_are_not_found));

        var act = () => CreateWriteService(dbContext).GetRemovalNoticesAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
        await _sourceRemovals.DidNotReceiveWithAnyArgs().DescribeAsync(default, default);
    }

    [Fact]
    public async Task Removal_notice_of_a_source_covers_that_source_only()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Removal_notice_of_a_source_covers_that_source_only));
        await SeedViewerAsync(dbContext);
        var (_, standby) = SeedTwoSourceLight(dbContext, Guid.NewGuid(), activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        _sourceRemovals.DescribeAsync(Arg.Any<RemovedDeviceSource>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<string?>($"{call.Arg<RemovedDeviceSource>().ExternalId} leaves the network."));

        var notices = await CreateWriteService(dbContext).GetSourceRemovalNoticesAsync(standby);

        notices.Should().ContainSingle().Which.Notice.Should().Be("ext-standby leaves the network.");
        await _sourceRemovals.Received(1).DescribeAsync(Arg.Any<RemovedDeviceSource>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removal_notice_of_an_unknown_source_is_not_found()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Removal_notice_of_an_unknown_source_is_not_found));

        var act = () => CreateWriteService(dbContext).GetSourceRemovalNoticesAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<DeviceSourceNotFoundException>();
    }

    [Fact]
    public async Task Removal_notices_are_not_given_to_a_caller_who_may_not_view_the_device_and_no_plugin_is_asked()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Removal_notices_are_not_given_to_a_caller_who_may_not_view_the_device_and_no_plugin_is_asked));
        await SeedViewerAsync(dbContext);
        var deviceId = Guid.NewGuid();
        var (_, standby) = SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        await dbContext.SaveChangesAsync();
        _authorizationService.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], false, false, "RolePermissions", null)));
        var service = CreateWriteService(dbContext);

        await service.Invoking(s => s.GetRemovalNoticesAsync(deviceId)).Should().ThrowAsync<LogicalDeviceNotFoundException>();
        await service.Invoking(s => s.GetSourceRemovalNoticesAsync(standby)).Should().ThrowAsync<LogicalDeviceNotFoundException>();
        await _sourceRemovals.DidNotReceiveWithAnyArgs().DescribeAsync(default, default);
    }

    [Fact]
    public async Task RemoveSourceAsync_concurrent_on_both_sources_never_leaves_a_zero_source_device()
    {
        var dbName = nameof(RemoveSourceAsync_concurrent_on_both_sources_never_leaves_a_zero_source_device);
        using var seedContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(seedContext);

        var deviceId = Guid.NewGuid();
        var (activeSource, standbySource) = SeedTwoSourceLight(seedContext, deviceId, activeBrightness: 10, standbyBrightness: 90);
        await seedContext.SaveChangesAsync();

        var parkStandby = new ParkBeforeSourceDelete(TimeSpan.FromSeconds(2));
        using var standbyContext = TestDbContextFactory.Create(dbName, ensureFresh: false, interceptors: [parkStandby]);
        using var activeContext = TestDbContextFactory.Create(dbName, ensureFresh: false);

        var standbyService = CreateIsolatedWriteService(standbyContext);
        var activeService = CreateIsolatedWriteService(activeContext);

        var standbyRemoval = Task.Run(() => Attempt(() => standbyService.RemoveSourceAsync(standbySource)));
        if (!await parkStandby.WaitUntilParkedAsync(TimeSpan.FromSeconds(60)))
        {
            var early = await standbyRemoval;
            throw new InvalidOperationException(
                "the standby removal never reached its own write, so the two removals never raced. "
                + $"It returned {early.Response?.ToString() ?? "nothing"}; error: {early.Error}");
        }
        var activeRemoval = Task.Run(() => Attempt(() => activeService.RemoveSourceAsync(activeSource)));

        var outcomes = await Task.WhenAll(standbyRemoval, activeRemoval);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var deviceSurvived = await freshContext.LogicalDevices.AnyAsync(d => d.Id == deviceId);
        var survivingSources = await freshContext.DeviceSources
            .CountAsync(s => EF.Property<Guid>(s, "LogicalDeviceId") == deviceId);

        var diagnostics = string.Join(
            " | ",
            outcomes.Select(o => o.Error is null
                ? $"removed source {o.Response!.RemovedSourceId}, device {o.Response.RemovedLogicalDeviceId?.ToString() ?? "kept"}"
                : $"threw {o.Error.GetType().Name}: {o.Error.Message}"));

        (deviceSurvived && survivingSources == 0).Should().BeFalse(
            "a logical device with zero sources is not representable — it can never be commanded and can never be removed through a source id again. Outcomes: {0}",
            diagnostics);

        deviceSurvived.Should().BeFalse("both of the device's physical copies were removed. Outcomes: {0}", diagnostics);
        survivingSources.Should().Be(0, "outcomes: {0}", diagnostics);
        outcomes.Count(o => o.Response?.RemovedLogicalDeviceId == deviceId).Should().Be(
            1, "exactly one of the two removals is the one that took the LAST source, and it must report the cascade");
        outcomes.Should().NotBeEmpty().And.OnlyContain(
            o => o.Error == null,
            "serializing the two removals must let both succeed, never surface a raw Postgres error");
    }

    private static async Task<(Reeve.Contracts.RemovePhysicalDeviceResponse? Response, Exception? Error)> Attempt(
        Func<Task<Reeve.Contracts.RemovePhysicalDeviceResponse>> call)
    {
        try
        {
            return (await call(), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    private sealed class ParkBeforeSourceDelete(TimeSpan park) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private readonly SemaphoreSlim parked = new(0, 1);
        private int hasParked;

        public Task<bool> WaitUntilParkedAsync(TimeSpan timeout) => parked.WaitAsync(timeout);

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> NonQueryExecuting(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result)
        {
            ParkAsync(command.CommandText).GetAwaiter().GetResult();
            return result;
        }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await ParkAsync(command.CommandText);
            return result;
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            ParkAsync(command.CommandText).GetAwaiter().GetResult();
            return result;
        }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await ParkAsync(command.CommandText);
            return result;
        }

        private async Task ParkAsync(string commandText)
        {
            if (!commandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                || !commandText.Contains("device_sources", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Interlocked.Exchange(ref hasParked, 1) == 1) return;

            parked.Release();
            await Task.Delay(park);
        }
    }

    [Fact]
    public async Task RenameSourceAsync_sets_the_override_and_a_later_discovery_does_not_clear_it()
    {
        var dbName = nameof(RenameSourceAsync_sets_the_override_and_a_later_discovery_does_not_clear_it);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);

        var pluginInstanceId = Guid.NewGuid();
        dbContext.SeedPluginInstance(pluginInstanceId);

        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(pluginInstanceId, "0x00124b0022aa0001", "Light", "v1", _now);
        var device = new LogicalDevice(deviceId, "Light", "Vendor Name", null, source, _now);
        device.RecordSourceReportedName(source.Id, "Vendor Name", _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var logicalDevices = CreateWriteService(dbContext);
        await logicalDevices.RenameSourceAsync(source.Id, "Kitchen lamp");

        var runtime = new PluginDeviceRuntimeService(
            dbContext, _clock, _notifier, new NoOpDeviceRealtimeNotifier(),
            NullLogger<PluginDeviceRuntimeService>.Instance, IngestViewCaching.Standalone(_clock), new FakeLiveDeviceStates());
        await runtime.SyncDiscoveredDeviceAsync(
            new PluginDeviceRuntimeDiscoveryRequest(
                pluginInstanceId, "0x00124b0022aa0001", "0x00124b0022aa0001", "Light", "Vendor Renamed", "v1"),
            Array.Empty<Reeve.Contracts.Devices.DeviceCapabilityDto>(),
            Reeve.Contracts.Devices.SourceHealth.Online);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var persisted = await freshContext.DeviceSources.AsNoTracking().SingleAsync(s => s.Id == source.Id);
        persisted.FriendlyName.Should().Be("Kitchen lamp", "discovery must never clear the user's override");
        persisted.ReportedName.Should().Be("Vendor Renamed", "the vendor's own name is refreshed every sweep");
        persisted.DisplayName.Should().Be("Kitchen lamp", "the override wins over the reported name");

        var audit = await freshContext.AuditEntries.AsNoTracking().SingleAsync(entry => entry.EventType == "devices.source.renamed");
        audit.UserId.Should().Be(_userId);
        audit.MetadataJson.Should().Contain(source.Id.ToString()).And.Contain("Kitchen lamp");
    }

    [Fact]
    public async Task RenameSourceChannelsAsync_stores_the_names_on_that_source_only()
    {
        var dbName = nameof(RenameSourceChannelsAsync_stores_the_names_on_that_source_only);
        using var dbContext = TestDbContextFactory.Create(dbName);
        await SeedViewerAsync(dbContext);

        var pluginInstanceId = Guid.NewGuid();
        dbContext.SeedPluginInstance(pluginInstanceId);
        var source = new DeviceSource(pluginInstanceId, "0x00124b0022aa0002", "Outlet", "v1", _now);
        var device = new LogicalDevice(Guid.NewGuid(), "Outlet", "Plug", null, source, _now);
        dbContext.LogicalDevices.Add(device);
        var descriptor = new Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Outlet,
            [
                new Reeve.Contracts.Devices.Canonical.CapabilityAvailability("outlet.channels", Reeve.Contracts.Devices.Canonical.CapabilityKind.Channel, true, "Channels")
                {
                    Channels =
                    [
                        new Reeve.Contracts.Devices.Canonical.ChannelDeclaration(1, null, "Channel 1"),
                        new Reeve.Contracts.Devices.Canonical.ChannelDeclaration(2, null, "Channel 2"),
                    ],
                },
            ]);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, _now, _now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
        await dbContext.SaveChangesAsync();

        var notifier = Substitute.For<Reeve.Application.Devices.IDeviceRealtimeNotifier>();
        var definitions = Devices.DeviceDefinitions.Capture(notifier);
        var logicalDevices = CreateIsolatedWriteService(dbContext, Devices.DeviceDefinitions.Announcer(dbContext, notifier));
        await logicalDevices.RenameSourceChannelsAsync(source.Id, new Dictionary<string, string?>
        {
            ["outlet.channels[1].isOn"] = "Lamp",
            ["outlet.channels[2].isOn"] = "Heater",
        });
        await logicalDevices.RenameSourceChannelsAsync(source.Id, new Dictionary<string, string?> { ["outlet.channels[2].isOn"] = null });

        definitions.Should().HaveCount(2);
        using var restContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        await Devices.DeviceDefinitions.ShouldEqualRestAsync(definitions[^1], restContext, _clock);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var persisted = await freshContext.DeviceSources.AsNoTracking().SingleAsync(s => s.Id == source.Id);
        persisted.ChannelLabels.Should().Equal(new Dictionary<string, string> { ["outlet.channels[1].isOn"] = "Lamp" });
        (await freshContext.DeviceChannelLabels.AnyAsync()).Should().BeFalse("the merged device's own labels are a separate store");

        (await freshContext.AuditEntries.CountAsync(entry => entry.EventType == "devices.source.channels_renamed")).Should().Be(2);

        var detail = await CreateReadService(freshContext).GetPhysicalDeviceAsync(_userId, source.Id);
        var channelLabels = detail.AvailabilityDescriptor!.Capabilities.Single(c => c.Key == "outlet.channels").Channels!.Select(c => c.Label);
        channelLabels.Should().Equal("Lamp", "Channel 2");

        var notAChannel = () => logicalDevices.RenameSourceChannelsAsync(source.Id, new Dictionary<string, string?> { ["outlet.power"] = "Lamp" });
        await notAChannel.Should().ThrowAsync<ArgumentException>();

        var notReported = () => logicalDevices.RenameSourceChannelsAsync(source.Id, new Dictionary<string, string?> { ["outlet.channels[7].isOn"] = "Ghost" });
        await notReported.Should().ThrowAsync<ArgumentException>("a name can only go on a channel the device reports");

        var tooMany = () => logicalDevices.RenameSourceChannelsAsync(
            source.Id, Enumerable.Range(0, 65).ToDictionary(i => $"outlet.channels[{i}].isOn", _ => (string?)"x"));
        await tooMany.Should().ThrowAsync<ArgumentException>();

        await logicalDevices.RenameSourceChannelsAsync(source.Id, new Dictionary<string, string?> { ["outlet.channels[7].isOn"] = null });
    }

    [Fact]
    public async Task Detail_reads_only_the_top_20_command_log_rows_from_the_database()
    {
        var dbName = nameof(Detail_reads_only_the_top_20_command_log_rows_from_the_database);
        var sql = new RecordedSql();
        using var dbContext = TestDbContextFactory.Create(dbName, interceptors: [sql]);
        await SeedViewerAsync(dbContext);

        var deviceId = Guid.NewGuid();
        var (subject, sibling) = SeedTwoSourceLight(dbContext, deviceId, activeBrightness: 10, standbyBrightness: 90);

        for (var minute = 0; minute < 30; minute++)
        {
            dbContext.DeviceCommandLogs.Add(new DeviceCommandLog(
                Guid.NewGuid(), deviceId, null, $"subject-{minute:D2}", "{}",
                CommandExecutionStatus.Succeeded, _now.AddMinutes(minute), subject));
        }

        for (var minute = 30; minute < 40; minute++)
        {
            dbContext.DeviceCommandLogs.Add(new DeviceCommandLog(
                Guid.NewGuid(), deviceId, null, $"sibling-{minute:D2}", "{}",
                CommandExecutionStatus.Succeeded, _now.AddMinutes(minute), sibling));
            dbContext.DeviceCommandLogs.Add(new DeviceCommandLog(
                Guid.NewGuid(), deviceId, null, $"logical-{minute:D2}", "{}",
                CommandExecutionStatus.Succeeded, _now.AddMinutes(minute), null));
        }

        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();

        var service = CreateReadService(dbContext);
        sql.Clear();

        var detail = await service.GetPhysicalDeviceAsync(_userId, subject);

        detail.RecentCommands.Should().HaveCount(20);
        detail.RecentCommands.Select(entry => entry.CommandName).Should().Equal(
            Enumerable.Range(10, 20).Reverse().Select(minute => $"subject-{minute:D2}"),
            "newest first, this source only, capped at 20");

        var commandLogReads = sql.Statements
            .Where(statement => statement.Contains("device_command_logs", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        commandLogReads.Should().ContainSingle("the detail must touch the command log exactly once");

        var statement = commandLogReads[0];
        var lastClause = statement
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Last();

        lastClause.Should().StartWith("LIMIT",
            "the row cap must bind the command-log result set itself — a LIMIT on the principal "
            + "subquery alone would leave the joined log rows unbounded");
        statement.Should().NotContain("core.logical_devices",
            "the log must be read on its own, not dragged in as a collection Include on the device aggregate");
    }

    private async Task SeedViewerAsync(ReeveDbContext dbContext)
    {
        await dbContext.SeedUserAsync(_userId);
        if (!dbContext.UserRoles.Local.Any(role => role.UserId == _userId && role.RoleId == SeedIds.HouseholdMemberRoleId))
        {
            dbContext.UserRoles.Add(new UserRole(_userId, SeedIds.HouseholdMemberRoleId, _now));
        }
    }

    private PhysicalDeviceService CreateReadService(ReeveDbContext dbContext)
    {
        var accessContexts = TestAccessContexts.Create(dbContext,
            _authorizationService, _currentUserAccessor);

        return new PhysicalDeviceService(
            dbContext, _clock, _currentUserAccessor, _authorizationService, accessContexts,
            _plugins, TestSessionLoss.None(), new FakeLiveDeviceStates(), PluginViews.Over(dbContext));
    }

    private LogicalDeviceService CreateIsolatedWriteService(
        ReeveDbContext dbContext,
        Reeve.Infrastructure.Devices.IDeviceDefinitionAnnouncer? definitions = null)
    {
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.UserId.Returns(_userId);
        currentUser.Principal.Returns((ClaimsPrincipal?)null);

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], true, true, "RolePermissions", null)));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.manage"]));

        return new LogicalDeviceService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            _clock,
            Substitute.For<ILogicalDeviceRealtimeNotifier>(),
            NullLogger<LogicalDeviceService>.Instance,
            currentUser,
            authorization,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), definitions ?? new RecordingDefinitionAnnouncer(), PluginViews.Over(dbContext));
    }

    private LogicalDeviceService CreateWriteService(
        ReeveDbContext dbContext,
        Reeve.Application.Devices.ModelChanges.IDeviceModelGate? modelGate = null,
        RecordingDefinitionAnnouncer? definitions = null)
        => new(
            dbContext,
            modelGate ?? NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            _clock,
            _notifier,
            NullLogger<LogicalDeviceService>.Instance,
            _currentUserAccessor,
            _authorizationService,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), _sourceRemovals,
            new NoWorkflowDraftRewrites(),
            new FakeLiveDeviceStates(), new RecordingSourceSwitches(),
            definitions ?? new RecordingDefinitionAnnouncer(), PluginViews.Over(dbContext));

    private sealed class RecordedSql : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private readonly List<string> statements = [];

        public IReadOnlyList<string> Statements
        {
            get { lock (statements) { return statements.ToArray(); } }
        }

        public void Clear()
        {
            lock (statements) { statements.Clear(); }
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Record(command.CommandText);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command.CommandText);
            return ValueTask.FromResult(result);
        }

        private void Record(string commandText)
        {
            lock (statements) { statements.Add(commandText); }
        }
    }

    private DeviceSource NewSource(string externalId, string deviceType = "Light")
        => new(Guid.NewGuid(), externalId, deviceType, "v1", _now);

    private (Guid ActiveSourceId, Guid StandbySourceId) SeedTwoSourceLight(
        ReeveDbContext dbContext, Guid deviceId, int activeBrightness, int standbyBrightness)
    {
        var active = NewSource("ext-active");
        var standby = NewSource("ext-standby");
        var device = new LogicalDevice(deviceId, "Light", "Kitchen light", null, active, _now);
        device.AttachSource(standby, _now);
        dbContext.LogicalDevices.Add(device);

        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            active.Id, null, _now, _now, typedStateJson: CanonicalLight(deviceId, "ext-active", activeBrightness)));
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            standby.Id, null, _now, _now, typedStateJson: CanonicalLight(deviceId, "ext-standby", standbyBrightness)));

        return (active.Id, standby.Id);
    }

    private JsonDocument CanonicalLight(Guid deviceId, string externalId, int brightness)
    {
        var canonical = new Reeve.Contracts.Devices.Canonical.LightDevice(
            deviceId, externalId, "Kitchen light", Online: true, LastUpdateUtc: _now,
            IsOn: true, Brightness: brightness);
        return JsonSerializer.SerializeToDocument(canonical, TypedStateSerializerOptions);
    }

    private static readonly JsonSerializerOptions TypedStateSerializerOptions =
        new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
}
