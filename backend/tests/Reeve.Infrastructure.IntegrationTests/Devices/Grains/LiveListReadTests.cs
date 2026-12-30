using System.Data.Common;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Contracts.Devices;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveListReadTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    public enum Listing
    {
        Typed,
        TypedBulk,
        Physical,
    }

    [Theory]
    [InlineData(Listing.Typed)]
    [InlineData(Listing.TypedBulk)]
    [InlineData(Listing.Physical)]
    public async Task A_list_shows_a_row_only_the_writer_has(Listing listing)
    {
        var device = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        await using var database = world.Database();

        var brightness = await ListedBrightnessAsync(listing, database, device, userId);

        brightness.Should().Be(70);
        (await world.RowAsync(device.SourceId))!.Version.Should().BeLessThan(100);
    }

    [Theory]
    [InlineData(Listing.Typed)]
    [InlineData(Listing.TypedBulk)]
    [InlineData(Listing.Physical)]
    public async Task A_stored_row_with_a_higher_version_wins_over_the_unwritten_one(Listing listing)
    {
        var device = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        await using var database = world.Database();
        await database.Database.ExecuteSqlAsync(
            $"UPDATE core.device_current_states SET state_version = 200 WHERE device_source_id = {device.SourceId}");

        var brightness = await ListedBrightnessAsync(listing, database, device, userId);

        brightness.Should().Be(10);
    }

    [Theory]
    [InlineData(Listing.Typed)]
    [InlineData(Listing.TypedBulk)]
    [InlineData(Listing.Physical)]
    public async Task A_row_stored_between_the_snapshot_and_the_query_is_not_lost(Listing listing)
    {
        var device = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        var flush = new FlushAfterStateQuery(world.Writer);
        await using var database = world.Database(flush);

        var brightness = await ListedBrightnessAsync(listing, database, device, userId);

        flush.Flushed.Should().BeTrue();
        brightness.Should().Be(70);
    }

    [Fact]
    public async Task The_household_push_shows_a_row_only_the_writer_has()
    {
        var device = await SeedAsync();
        var userId = await world.SeedMemberAsync(SeedIds.AdministratorRoleId);
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        var pushed = new List<DeviceStateChangedEvent>();
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(pushed.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var database = world.Database();
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var service = new HouseholdService(
            database, world.Authorization(database), world.Clock, Options.Create(new BabyMonitorOptions()),
            TestSessionLoss.None(), HomeConfigs.Over(database), TestDeviceAccess.SessionCaller(), world.States, notifier);

        await service.UpdateDeviceMetadataAsync(userId, device.DeviceId, new UpdateDeviceMetadataRequest(
            device.Name, CriticalCapabilities: new Dictionary<string, bool> { ["light.brightness"] = true }));

        pushed.Should().ContainSingle().Which.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
    }

    [Fact]
    public async Task The_logical_device_list_shows_when_a_row_only_the_writer_has_was_seen()
    {
        var device = await SeedAsync();
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        await using var database = world.Database();
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(Guid.NewGuid());
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => (System.Linq.Expressions.Expression<Func<LogicalDevice, bool>>)(found => found.Id == device.DeviceId));
        var service = new LogicalDeviceService(
            database,
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            world.Clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            accessor,
            authorization,
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(),
            Substitute.For<Reeve.Application.Devices.ISourceRemovalNotifier>(),
            new NoWorkflowDraftRewrites(),
            world.States, new RecordingSourceSwitches());

        var page = await service.ListAsync(new LogicalDeviceListFilter());

        page.Items.Should().ContainSingle().Which.Sources.Should().ContainSingle()
            .Which.LastSeenAtUtc.Should().Be(LiveDeviceWorld.ReportedAt);
    }

    [Fact]
    public async Task The_logical_device_read_shows_when_a_row_only_the_writer_has_was_seen()
    {
        var device = await SeedAsync();
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        await using var database = world.Database();

        var read = await LogicalDevices(database, new NoOpLogicalDeviceRealtimeNotifier()).GetByIdAsync(device.DeviceId);

        read.Sources.Should().ContainSingle().Which.LastSeenAtUtc.Should().Be(LiveDeviceWorld.ReportedAt);
    }

    [Fact]
    public async Task A_source_rename_pushes_when_a_row_only_the_writer_has_was_seen()
    {
        var device = await SeedAsync();
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        var (notifier, pushed) = CapturingNotifier();
        await using var database = world.Database();

        await LogicalDevices(database, notifier).RenameSourceAsync(device.SourceId, "Left lamp");

        pushed.Should().ContainSingle().Which.Snapshot.Sources.Should().ContainSingle()
            .Which.LastSeenAtUtc.Should().Be(LiveDeviceWorld.ReportedAt);
    }

    [Fact]
    public async Task A_detach_pushes_when_the_source_that_stays_was_last_heard_although_its_row_is_stored_meanwhile()
    {
        var device = await SeedAsync();
        var second = await DeviceRows.AddSourceAsync(
            world.ConnectionString, device.DeviceId,
            new StoredState(LiveDeviceWorld.Json(TestLamps.Light(brightness: 20))));
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        var (notifier, pushed) = CapturingNotifier();
        var flush = new FlushBeforeSave(world.Writer);
        await using var database = world.Database(flush);

        await LogicalDevices(database, notifier).DetachSourceAsync(device.DeviceId, second);

        flush.Flushed.Should().BeTrue();
        pushed.Should().ContainSingle(change => change.LogicalDeviceId == device.DeviceId)
            .Which.Snapshot.Sources.Should().ContainSingle()
            .Which.LastSeenAtUtc.Should().Be(LiveDeviceWorld.ReportedAt);
    }

    [Fact]
    public async Task A_health_change_pushes_when_the_source_was_last_heard_although_its_row_is_stored_meanwhile()
    {
        var device = await SeedAsync();
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        var (notifier, pushed) = CapturingNotifier();
        var flush = new FlushBeforeSave(world.Writer);
        await using var services = world.InvalidatingServices();
        await using var database = world.Database(flush);
        var runtime = new PluginDeviceRuntimeService(
            database, world.Clock, notifier, Substitute.For<IDeviceRealtimeNotifier>(),
            NullLogger<PluginDeviceRuntimeService>.Instance, world.IngestViews(services), world.States);

        await runtime.RecordSourceHealthAsync(
            device.DeviceId, device.SourceId, Reeve.Contracts.Devices.SourceHealth.Offline);

        flush.Flushed.Should().BeTrue();
        pushed.Should().ContainSingle().Which.Snapshot.Sources.Should().ContainSingle()
            .Which.LastSeenAtUtc.Should().Be(LiveDeviceWorld.ReportedAt);
    }

    [Fact]
    public async Task A_rehome_pushes_when_a_row_only_the_writer_has_was_seen()
    {
        var left = await SeedAsync();
        var joined = await SeedAsync();
        world.Offer(left, TestLamps.Light(brightness: 70), 100);
        world.Offer(joined, TestLamps.Light(brightness: 70), 100);
        var (notifier, pushed) = CapturingNotifier();
        await using var services = world.InvalidatingServices();
        await using var database = world.Database();
        var runtime = new PluginDeviceRuntimeService(
            database, world.Clock, notifier, Substitute.For<IDeviceRealtimeNotifier>(),
            NullLogger<PluginDeviceRuntimeService>.Instance, world.IngestViews(services), world.States);

        await runtime.NotifyRehomedAsync(left.DeviceId, joined.DeviceId, null, null);

        pushed.Select(change => change.LogicalDeviceId).Should().BeEquivalentTo([left.DeviceId, joined.DeviceId]);
        pushed.SelectMany(change => change.Snapshot.Sources).Should().HaveCount(2)
            .And.OnlyContain(source => source.LastSeenAtUtc == LiveDeviceWorld.ReportedAt);
    }

    [Fact]
    public async Task An_instance_outage_pushes_when_a_row_only_the_writer_has_was_seen()
    {
        var device = await SeedAsync();
        world.Offer(device, TestLamps.Light(brightness: 70), 100);
        var (notifier, pushed) = CapturingNotifier();
        await using var services = world.InvalidatingServices();
        await using var database = world.Database();
        var outage = new PluginInstanceOutage(
            database, Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(), world.Clock, notifier,
            Substitute.For<IDeviceRealtimeNotifier>(), world.IngestViews(services),
            Options.Create(new AutomationFreshnessOptions()), world.States, new RecordingSourceSwitches(), NullLogger<PluginInstanceOutage>.Instance);

        await outage.RecordAsync(device.PluginInstanceId, CancellationToken.None);

        pushed.Should().ContainSingle().Which.Snapshot.Sources.Should().ContainSingle()
            .Which.LastSeenAtUtc.Should().Be(LiveDeviceWorld.ReportedAt);
    }

    private static (ILogicalDeviceRealtimeNotifier Notifier, List<LogicalDeviceChangedEvent> Pushed) CapturingNotifier()
    {
        var pushed = new List<LogicalDeviceChangedEvent>();
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        notifier.NotifyLogicalDeviceChangedAsync(Arg.Do<LogicalDeviceChangedEvent>(pushed.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return (notifier, pushed);
    }

    private LogicalDeviceService LogicalDevices(ReeveDbContext database, ILogicalDeviceRealtimeNotifier notifier)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(Guid.NewGuid());
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), true, true, "test", null));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.view", "devices.control", "devices.manage"]));
        return new LogicalDeviceService(
            database,
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            world.Clock,
            notifier,
            NullLogger<LogicalDeviceService>.Instance,
            accessor,
            authorization,
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(),
            Substitute.For<Reeve.Application.Devices.ISourceRemovalNotifier>(),
            new NoWorkflowDraftRewrites(),
            world.States, new RecordingSourceSwitches());
    }

    private sealed class FlushBeforeSave(DeviceStateWriter writer) : SaveChangesInterceptor
    {
        public bool Flushed { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Flushed)
            {
                Flushed = true;
                await writer.FlushAsync(cancellationToken);
            }

            return result;
        }
    }

    private Task<SeededDevice> SeedAsync() =>
        world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());

    private async Task<double?> ListedBrightnessAsync(
        Listing listing, ReeveDbContext database, SeededDevice device, Guid userId)
    {
        var plugins = LiveDeviceWorld.Plugin(device).Manager;
        if (listing == Listing.Physical)
        {
            var authorization = world.Authorization(database);
            var accessor = Substitute.For<ICurrentUserAccessor>();
            var physical = new PhysicalDeviceService(
                database, world.Clock, accessor, authorization,
                TestAccessContexts.Create(database, authorization, accessor),
                plugins, TestSessionLoss.None(), world.States);
            var rows = await physical.GetPhysicalDevicesAsync(userId);
            return rows.Single(row => row.DeviceSourceId == device.SourceId).CanonicalState!["light.brightness"]!.Number;
        }

        var service = world.DeviceService(database, plugins, world.States);
        if (listing == Listing.TypedBulk)
        {
            var details = await service.GetTypedDevicesBulkAsync(userId, [device.DeviceId]);
            return details.Single().CanonicalState!["light.brightness"]!.Number;
        }

        var summaries = await service.GetTypedDevicesAsync(userId);
        return summaries.Single(summary => summary.Id == device.DeviceId).CanonicalState!["light.brightness"]!.Number;
    }

    private sealed class FlushAfterStateQuery(DeviceStateWriter writer) : DbCommandInterceptor
    {
        public bool Flushed { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (!Flushed && command.CommandText.Contains("device_current_states", StringComparison.Ordinal))
            {
                Flushed = true;
                await writer.FlushAsync(cancellationToken);
            }

            return result;
        }
    }
}
