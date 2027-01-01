using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using NSubstitute;
using Reeve.Application.Household;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class LogicalDeviceServiceTests
{
    private readonly DateTimeOffset _now = new(2026, 4, 26, 20, 0, 0, TimeSpan.Zero);
    private readonly TestClock _clock;
    private readonly ICurrentUserAccessor _currentUserAccessor = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService _authorizationService = Substitute.For<IAuthorizationService>();

    public LogicalDeviceServiceTests()
    {
        _clock = new TestClock(_now);
        _currentUserAccessor.UserId.Returns(Guid.NewGuid());
        _currentUserAccessor.Principal.Returns((ClaimsPrincipal?)null);
        _authorizationService.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], true, true, "RolePermissions", null)));
        _authorizationService.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { "devices.view", "devices.control", "devices.manage" }));
    }

    private LogicalDeviceService CreateService(ReeveDbContext dbContext, ILogicalDeviceRealtimeNotifier? notifier = null,
        Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts? deviceAlerts = null,
        Reeve.Application.Devices.ModelChanges.IDeviceModelGate? modelGate = null,
        RecordingDefinitionAnnouncer? definitions = null)
    {
        return new LogicalDeviceService(
            dbContext,
            modelGate ?? NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            _clock,
            notifier ?? new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            _currentUserAccessor,
            _authorizationService,
            deviceAlerts ?? NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), definitions ?? new RecordingDefinitionAnnouncer(), PluginViews.Over(dbContext), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());
    }

    private async Task SweepHoldsAsync(string dbName)
    {
        using var db = TestDbContextFactory.Create(dbName, ensureFresh: false);
        await new Reeve.Infrastructure.Devices.ModelFindings.AutomationHoldSweep(db,
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(),
            new FakeConfigView<Reeve.Infrastructure.Devices.Reconciling.DeviceState>(Reeve.Infrastructure.Devices.Reconciling.DeviceState.Load([])),
            _clock).RunAsync(CancellationToken.None);
    }

    [Fact]
    public async Task GetByIdAsync_returns_dto_with_active_source_and_capabilities()
    {
        var id = Guid.NewGuid();
        var dbName = nameof(GetByIdAsync_returns_dto_with_active_source_and_capabilities);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var caps = new List<Reeve.Domain.Entities.DeviceCapabilityDto> { new("onoff", "On/Off", true) };
        var source = CreateSource("ext-1");
        var device = new LogicalDevice(id, "Light", "Bulb", null, source, _now);
        device.RecordSourceCapabilities(source.Id, caps, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var dto = await service.GetByIdAsync(id);

        dto.Id.Should().Be(id);
        dto.Sources.Should().HaveCount(1);
        dto.Sources[0].Capabilities.Should().HaveCount(1);
        dto.ActiveSourceId.Should().Be(source.Id);
    }

    [Fact]
    public async Task GetByIdAsync_unknown_id_throws_LogicalDeviceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_unknown_id_throws_LogicalDeviceNotFoundException));
        var service = CreateService(dbContext);

        var act = () => service.GetByIdAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task ListAsync_filters_by_room()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ListAsync_filters_by_room));
        var service = CreateService(dbContext);
        var roomId = Guid.NewGuid();
        var homeId = Guid.NewGuid();
        dbContext.SeedRoom(roomId, homeId);

        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Room Device", roomId, CreateSource("ext-room"), _now));

        var otherRoomId = Guid.NewGuid();
        dbContext.SeedRoom(otherRoomId, homeId);
        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Other Device", otherRoomId, CreateSource("ext-other"), _now));
        await dbContext.SaveChangesAsync();

        var result = await service.ListAsync(new LogicalDeviceListFilter { RoomId = roomId });

        result.Items.Should().ContainSingle(i => i.FriendlyName == "Room Device");
    }

    [Fact]
    public async Task ListAsync_filters_by_device_type()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ListAsync_filters_by_device_type));
        var service = CreateService(dbContext);

        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Bulb", null, CreateSource("s1", "Light"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Switch", "Toggle", null, CreateSource("s2", "Switch"), _now));
        await dbContext.SaveChangesAsync();

        var result = await service.ListAsync(new LogicalDeviceListFilter { DeviceType = "Light" });

        result.Items.Should().ContainSingle(i => i.DeviceType == "Light");
    }

    [Fact]
    public async Task ListAsync_filters_by_search_term_case_insensitive()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ListAsync_filters_by_search_term_case_insensitive));
        var service = CreateService(dbContext);

        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Living Room Bulb", null, CreateSource("s1"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Kitchen Light", null, CreateSource("s2"), _now));
        await dbContext.SaveChangesAsync();

        var result = await service.ListAsync(new LogicalDeviceListFilter { SearchTerm = " BULB " });

        result.Items.Should().ContainSingle(i => i.FriendlyName == "Living Room Bulb");
    }

    [Fact]
    public async Task ListAsync_paginates()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ListAsync_paginates));
        var service = CreateService(dbContext);

        for (int i = 1; i <= 25; i++)
        {
            dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", $"Device {i:D2}", null, CreateSource($"ext-{i}"), _now));
        }
        await dbContext.SaveChangesAsync();

        var result = await service.ListAsync(new LogicalDeviceListFilter { PageIndex = 1, PageSize = 10 });

        result.Items.Should().HaveCount(10);
        result.TotalCount.Should().Be(25);
        result.Items[0].FriendlyName.Should().Be("Device 11");
    }

    [Fact]
    public async Task MergeAsync_merges_sources_and_deletes_source_aggregate()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_merges_sources_and_deletes_source_aggregate));
        var definitions = new RecordingDefinitionAnnouncer();
        var service = CreateService(dbContext, definitions: definitions);

        var targetId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var source1 = CreateSource("ext-1");
        var source2 = CreateSource("ext-2");

        dbContext.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Target", null, source1, _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(sourceId, "Light", "Source", null, source2, _now));
        await dbContext.SaveChangesAsync();

        var returnedId = await service.MergeAsync(targetId, sourceId);

        returnedId.Should().Be(targetId);
        definitions.Announced.Should().Equal(targetId);
        var reloadedTarget = await dbContext.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == targetId);
        reloadedTarget.Sources.Should().HaveCount(2);
        reloadedTarget.Sources.Should().Contain(s => s.ExternalId == "ext-2");
        (await dbContext.LogicalDevices.AnyAsync(d => d.Id == sourceId)).Should().BeFalse();
    }

    [Fact]
    public async Task MergeAsync_drops_the_suggestions_of_the_merged_away_device_and_keeps_the_others()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_drops_the_suggestions_of_the_merged_away_device_and_keeps_the_others));
        var service = CreateService(dbContext);
        var targetId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var thirdId = Guid.NewGuid();
        var fourthId = Guid.NewGuid();
        dbContext.SeedLogicalDevices(targetId, sourceId, thirdId, fourthId);
        var unrelated = new MergeSuggestion(thirdId, fourthId, Reeve.Domain.Entities.MergeMatchKind.Ieee, "other", _now);
        dbContext.MergeSuggestions.AddRange(
            new MergeSuggestion(targetId, sourceId, Reeve.Domain.Entities.MergeMatchKind.Ieee, "pair", _now),
            new MergeSuggestion(sourceId, thirdId, Reeve.Domain.Entities.MergeMatchKind.Ieee, "third", _now),
            unrelated);
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();

        await service.MergeAsync(targetId, sourceId);

        (await dbContext.MergeSuggestions.AsNoTracking().Select(s => s.Id).ToListAsync()).Should().Equal(unrelated.Id);
    }

    [Fact]
    public async Task DetachSourceAsync_gives_the_new_device_the_old_one_s_per_user_restrictions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DetachSourceAsync_gives_the_new_device_the_old_one_s_per_user_restrictions));
        var service = CreateService(dbContext);
        var hiddenFrom = new User(Guid.NewGuid(), "detach-hidden", "Hidden", "detach-hidden@example.com", UserStatus.Active, false);
        var limited = new User(Guid.NewGuid(), "detach-window", "Window", "detach-window@example.com", UserStatus.Active, false);
        dbContext.Users.AddRange(hiddenFrom, limited);
        var id = Guid.NewGuid();
        var s1 = CreateSource("ext-1");
        var s2 = CreateSource("ext-2");
        var device = new LogicalDevice(id, "Light", "Porch", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(hiddenFrom.Id, id, DeviceAccessOverrideMode.Hidden, _now));
        dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), limited.Id, id, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(16, 0)));
        await dbContext.SaveChangesAsync();

        var result = await service.DetachSourceAsync(id, s2.Id);

        (await dbContext.DeviceAccessOverrides.AsNoTracking().Where(o => o.LogicalDeviceId == result.NewLogicalDeviceId)
            .Select(o => new { o.UserId, o.Mode }).ToListAsync())
            .Should().Equal(new { UserId = hiddenFrom.Id, Mode = DeviceAccessOverrideMode.Hidden });
        (await dbContext.DeviceAccessTimeWindows.AsNoTracking().Where(w => w.LogicalDeviceId == result.NewLogicalDeviceId)
            .Select(w => new { w.UserId, w.DayOfWeek, w.StartTime, w.EndTime }).ToListAsync())
            .Should().Equal(new { UserId = limited.Id, DayOfWeek = DayOfWeek.Monday, StartTime = new TimeOnly(8, 0), EndTime = new TimeOnly(16, 0) });
        (await dbContext.DeviceAccessOverrides.AsNoTracking().CountAsync(o => o.LogicalDeviceId == id)).Should().Be(1);
    }

    [Fact]
    public async Task DetachSourceAsync_non_primary_creates_new_aggregate_keeps_original_id()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DetachSourceAsync_non_primary_creates_new_aggregate_keeps_original_id));
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var s1 = CreateSource("ext-1");
        var s2 = CreateSource("ext-2");
        var device = new LogicalDevice(id, "Light", "Multi", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var result = await service.DetachSourceAsync(id, s2.Id);

        result.OriginalLogicalDeviceId.Should().Be(id);
        result.NewLogicalDeviceId.Should().NotBe(id);

        var oldAggregate = await dbContext.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
        oldAggregate.Sources.Should().HaveCount(1);
        oldAggregate.Sources.Single().Id.Should().Be(s1.Id);

        var newAggregate = await dbContext.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == result.NewLogicalDeviceId);
        newAggregate.Sources.Should().HaveCount(1);
        newAggregate.Sources.Single().Id.Should().Be(s2.Id);
        newAggregate.FriendlyName.Should().Contain("Multi");
    }

    [Fact]
    public async Task DetachSourceAsync_primary_keeps_original_id_on_remaining()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DetachSourceAsync_primary_keeps_original_id_on_remaining));
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var s1 = CreateSource("ext-1");
        var s2 = CreateSource("ext-2");
        var device = new LogicalDevice(id, "Light", "Multi", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var result = await service.DetachSourceAsync(id, s1.Id);

        result.OriginalLogicalDeviceId.Should().Be(id);

        var oldAggregate = await dbContext.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
        oldAggregate.Sources.Should().HaveCount(1);
        oldAggregate.Sources.Single().Id.Should().Be(s2.Id);
        oldAggregate.Sources.Single().Priority.Should().Be(0);
    }

    [Fact]
    public async Task PromotePrimaryAsync_persists_priorities()
    {
        var dbName = nameof(PromotePrimaryAsync_persists_priorities);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        await service.PromotePrimaryAsync(id, s2.Id);

        using var freshContext = TestDbContextFactory.Create(dbName, false);
        var reloaded = await freshContext.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
        reloaded.Sources.Single(s => s.Id == s2.Id).Priority.Should().Be(0);
        reloaded.Sources.Single(s => s.Id == s1.Id).Priority.Should().Be(1);
    }

    [Fact]
    public async Task SetFailoverPolicyAsync_persists()
    {
        var dbName = nameof(SetFailoverPolicyAsync_persists);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        await service.SetFailoverPolicyAsync(id, Reeve.Contracts.Devices.FailoverPolicy.Sticky);

        using var freshContext = TestDbContextFactory.Create(dbName, false);
        var reloaded = await freshContext.LogicalDevices.SingleAsync(d => d.Id == id);
        reloaded.FailoverPolicy.Should().Be(Reeve.Domain.Entities.FailoverPolicy.Sticky);
    }

    [Fact]
    public async Task ReorderPrioritiesAsync_persists()
    {
        var dbName = nameof(ReorderPrioritiesAsync_persists);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        await service.ReorderPrioritiesAsync(id, new[] { s2.Id, s1.Id });

        using var freshContext = TestDbContextFactory.Create(dbName, false);
        var reloaded = await freshContext.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
        reloaded.Sources.Single(s => s.Id == s2.Id).Priority.Should().Be(0);
        reloaded.Sources.Single(s => s.Id == s1.Id).Priority.Should().Be(1);
    }

    [Fact]
    public async Task RenameAsync_persists_trimmed_name()
    {
        var dbName = nameof(RenameAsync_persists_trimmed_name);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Old", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        await service.RenameAsync(id, "  New Name  ");

        using var freshContext = TestDbContextFactory.Create(dbName, false);
        var reloaded = await freshContext.LogicalDevices.SingleAsync(d => d.Id == id);
        reloaded.FriendlyName.Should().Be("New Name");
    }

    [Fact]
    public async Task AssignRoomAsync_persists()
    {
        var dbName = nameof(AssignRoomAsync_persists);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var homeId = Guid.NewGuid();
        dbContext.SeedRoom(roomId, homeId);
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        await service.AssignRoomAsync(id, roomId);

        using var freshContext = TestDbContextFactory.Create(dbName, false);
        var reloaded = await freshContext.LogicalDevices.SingleAsync(d => d.Id == id);
        reloaded.RoomId.Should().Be(roomId);
    }

    [Fact]
    public async Task AssignRoomAsync_unknown_aggregate_throws_LogicalDeviceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(AssignRoomAsync_unknown_aggregate_throws_LogicalDeviceNotFoundException));
        var service = CreateService(dbContext);

        var act = () => service.AssignRoomAsync(Guid.NewGuid(), null);

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task AssignRoomAsync_unknown_room_throws_RoomNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(AssignRoomAsync_unknown_room_throws_RoomNotFoundException));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        var act = () => service.AssignRoomAsync(id, Guid.NewGuid());

        await act.Should().ThrowAsync<RoomNotFoundException>();
    }

    [Fact]
    public async Task GetActiveSourceAsync_does_not_persist_when_unchanged()
    {
        var dbName = nameof(GetActiveSourceAsync_does_not_persist_when_unchanged);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var source = CreateSource();
        var device = new LogicalDevice(id, "Light", "Device", null, source, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var lastUpdated = device.UpdatedAtUtc;
        _clock.UtcNow = _now.AddMinutes(1);

        await service.GetActiveSourceAsync(id);

        using var freshContext = TestDbContextFactory.Create(dbName, false);
        var reloaded = await freshContext.LogicalDevices.SingleAsync(d => d.Id == id);
        reloaded.UpdatedAtUtc.Should().Be(lastUpdated);
    }

    [Fact]
    public async Task GetMergeSuggestionsAsync_returns_non_dismissed_only()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetMergeSuggestionsAsync_returns_non_dismissed_only));
        var service = CreateService(dbContext);

        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        dbContext.SeedLogicalDevices(leftId, rightId);
        dbContext.MergeSuggestions.Add(new MergeSuggestion(leftId, rightId, Reeve.Domain.Entities.MergeMatchKind.Ieee, "v1", _now));
        var dismissed = new MergeSuggestion(leftId, rightId, Reeve.Domain.Entities.MergeMatchKind.Name, "v2", _now);
        dismissed.Dismiss(_now);
        dbContext.MergeSuggestions.Add(dismissed);
        await dbContext.SaveChangesAsync();

        var result = await service.GetMergeSuggestionsAsync();

        result.Should().ContainSingle();
        result[0].MatchValue.Should().Be("v1");
    }

    [Fact]
    public async Task DismissMergeSuggestionAsync_flips_flag()
    {
        var dbName = nameof(DismissMergeSuggestionAsync_flips_flag);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        dbContext.SeedLogicalDevices(leftId, rightId);
        var suggestion = new MergeSuggestion(leftId, rightId, Reeve.Domain.Entities.MergeMatchKind.Ieee, "v1", _now);
        dbContext.MergeSuggestions.Add(suggestion);
        await dbContext.SaveChangesAsync();
        var suggestionId = suggestion.Id;

        await service.DismissMergeSuggestionAsync(suggestionId);

        using var freshContext = TestDbContextFactory.Create(dbName, false);
        var reloaded = await freshContext.MergeSuggestions.SingleAsync(s => s.Id == suggestionId);
        reloaded.Dismissed.Should().BeTrue();
        reloaded.DismissedAtUtc.Should().Be(_now);
    }

    [Fact]
    public async Task MergeAsync_with_mismatched_DeviceType_throws_LogicalDeviceMergeRejectedException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_with_mismatched_DeviceType_throws_LogicalDeviceMergeRejectedException));
        var service = CreateService(dbContext);

        var targetId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Target", null, CreateSource("ext-1", "Light"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(sourceId, "Switch", "Source", null, CreateSource("ext-2", "Switch"), _now));
        await dbContext.SaveChangesAsync();

        var act = () => service.MergeAsync(targetId, sourceId);

        await act.Should().ThrowAsync<LogicalDeviceMergeRejectedException>();
    }

    [Fact]
    public async Task MergeAsync_refuses_a_retired_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_refuses_a_retired_device));
        var service = CreateService(dbContext);
        var retiredSource = CreateSource("retired-source", "Light");
        var retired = new LogicalDevice(Guid.NewGuid(), "Light", "Retired", null, retiredSource, _now);
        var replacement = LogicalDevice.RehomeSource(retired, retiredSource.Id, "Switch", null, Guid.NewGuid(), _now.AddTicks(1)).Target;
        var active = new LogicalDevice(Guid.NewGuid(), "Light", "Active", null, CreateSource("active-source", "Light"), _now);
        dbContext.LogicalDevices.AddRange(retired, replacement, active);
        await dbContext.SaveChangesAsync();

        var act = () => service.MergeAsync(retired.Id, active.Id);

        await act.Should().ThrowAsync<LogicalDeviceMergeRejectedException>();
        (await dbContext.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == retired.Id)).IsRetired.Should().BeTrue();
        (await dbContext.DeviceSources.Where(source => source.ExternalId == "active-source")
            .Select(source => EF.Property<Guid>(source, "LogicalDeviceId")).SingleAsync()).Should().Be(active.Id);
    }

    [Fact]
    public async Task ListAsync_names_the_replacement_of_every_retired_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ListAsync_names_the_replacement_of_every_retired_device));
        for (var i = 0; i < 3; i++)
        {
            var source = CreateSource($"retired-{i}", "Light");
            var old = new LogicalDevice(Guid.NewGuid(), "Light", $"Old {i}", null, source, _now);
            var replacement = LogicalDevice.RehomeSource(old, source.Id, "Switch", null, Guid.NewGuid(), _now.AddTicks(1)).Target;
            replacement.Rename($"New {i}", _now.AddTicks(2));
            dbContext.LogicalDevices.AddRange(old, replacement);
        }
        await dbContext.SaveChangesAsync();

        var page = await CreateService(dbContext).ListAsync(new LogicalDeviceListFilter { PageIndex = 0, PageSize = 50 });

        page.Items.Where(item => item.RetiredAtUtc != null).Should().HaveCount(3)
            .And.OnlyContain(item => item.ReplacedByDeviceId != null && item.ReplacedByFriendlyName!.StartsWith("New "));
    }

    [Fact]
    public async Task ListAsync_hides_a_replacement_the_caller_cannot_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ListAsync_hides_a_replacement_the_caller_cannot_view));
        var source = CreateSource("retired", "Light");
        var old = new LogicalDevice(Guid.NewGuid(), "Light", "Old", null, source, _now);
        var replacement = LogicalDevice.RehomeSource(old, source.Id, "Switch", null, Guid.NewGuid(), _now.AddTicks(1)).Target;
        dbContext.LogicalDevices.AddRange(old, replacement);
        await dbContext.SaveChangesAsync();
        _authorizationService.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), replacement.Id)
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], false, false, "Override", null)));

        var page = await CreateService(dbContext).ListAsync(new LogicalDeviceListFilter { PageIndex = 0, PageSize = 50 });

        var retired = page.Items.Single(item => item.RetiredAtUtc != null);
        retired.ReplacedByDeviceId.Should().BeNull();
        retired.ReplacedByFriendlyName.Should().BeNull();
        retired.ReplacementRemoved.Should().BeFalse();
    }

    [Fact]
    public async Task GetByIdAsync_hides_a_replacement_the_caller_cannot_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_hides_a_replacement_the_caller_cannot_view));
        var source = CreateSource("retired", "Light");
        var old = new LogicalDevice(Guid.NewGuid(), "Light", "Old", null, source, _now);
        var replacement = LogicalDevice.RehomeSource(old, source.Id, "Switch", null, Guid.NewGuid(), _now.AddTicks(1)).Target;
        dbContext.LogicalDevices.AddRange(old, replacement);
        await dbContext.SaveChangesAsync();
        _authorizationService.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), replacement.Id)
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], false, false, "Override", null)));

        var dto = await CreateService(dbContext).GetByIdAsync(old.Id);

        dto.RetiredAtUtc.Should().NotBeNull();
        dto.ReplacedByDeviceId.Should().BeNull();
        dto.ReplacedByFriendlyName.Should().BeNull();
        dto.ReplacementRemoved.Should().BeFalse();
    }

    [Fact]
    public async Task MergeAsync_refuses_to_merge_a_retired_device_away()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_refuses_to_merge_a_retired_device_away));
        var service = CreateService(dbContext);
        var retiredSource = CreateSource("retired-source", "Light");
        var retired = new LogicalDevice(Guid.NewGuid(), "Light", "Retired", null, retiredSource, _now);
        var replacement = LogicalDevice.RehomeSource(retired, retiredSource.Id, "Switch", null, Guid.NewGuid(), _now.AddTicks(1)).Target;
        var active = new LogicalDevice(Guid.NewGuid(), "Light", "Active", null, CreateSource("active-source", "Light"), _now);
        dbContext.LogicalDevices.AddRange(retired, replacement, active);
        await dbContext.SaveChangesAsync();

        var act = () => service.MergeAsync(active.Id, retired.Id);

        await act.Should().ThrowAsync<LogicalDeviceMergeRejectedException>();
        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == retired.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task GetByIdAsync_says_the_replacement_was_removed_once_it_is_gone()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_says_the_replacement_was_removed_once_it_is_gone));
        var service = CreateService(dbContext);
        var source = CreateSource("retired-source", "Light");
        var retired = new LogicalDevice(Guid.NewGuid(), "Light", "Retired", null, source, _now);
        var replacement = LogicalDevice.RehomeSource(retired, source.Id, "Switch", null, Guid.NewGuid(), _now.AddTicks(1)).Target;
        dbContext.LogicalDevices.AddRange(retired, replacement);
        await dbContext.SaveChangesAsync();

        await service.RemoveAsync(replacement.Id);
        var dto = await service.GetByIdAsync(retired.Id);

        dto.RetiredAtUtc.Should().NotBeNull();
        dto.ReplacementRemoved.Should().BeTrue();
        dto.ReplacedByDeviceId.Should().BeNull();
        dto.ReplacedByFriendlyName.Should().BeNull();
    }

    [Fact]
    public async Task MergeAsync_into_self_throws_LogicalDeviceMergeRejectedException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_into_self_throws_LogicalDeviceMergeRejectedException));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();

        var act = () => service.MergeAsync(id, id);

        await act.Should().ThrowAsync<LogicalDeviceMergeRejectedException>();
    }

    [Fact]
    public async Task MergeAsync_unknown_target_throws_LogicalDeviceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_unknown_target_throws_LogicalDeviceNotFoundException));
        var service = CreateService(dbContext);

        var act = () => service.MergeAsync(Guid.NewGuid(), Guid.NewGuid());

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task MergeAsync_unknown_source_throws_LogicalDeviceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_unknown_source_throws_LogicalDeviceNotFoundException));
        var service = CreateService(dbContext);
        var targetId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Target", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        var act = () => service.MergeAsync(targetId, Guid.NewGuid());

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task DetachSourceAsync_only_source_throws_LogicalDeviceDetachRejectedException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DetachSourceAsync_only_source_throws_LogicalDeviceDetachRejectedException));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        var source = CreateSource();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, source, _now));
        await dbContext.SaveChangesAsync();

        var act = () => service.DetachSourceAsync(id, source.Id);

        await act.Should().ThrowAsync<LogicalDeviceDetachRejectedException>();
    }

    [Fact]
    public async Task DetachSourceAsync_unknown_source_throws_DeviceSourceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DetachSourceAsync_unknown_source_throws_DeviceSourceNotFoundException));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var act = () => service.DetachSourceAsync(id, Guid.NewGuid());

        await act.Should().ThrowAsync<DeviceSourceNotFoundException>();
    }

    [Fact]
    public async Task PromotePrimaryAsync_unknown_source_throws_DeviceSourceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(PromotePrimaryAsync_unknown_source_throws_DeviceSourceNotFoundException));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        var act = () => service.PromotePrimaryAsync(id, Guid.NewGuid());

        await act.Should().ThrowAsync<DeviceSourceNotFoundException>();
    }

    [Fact]
    public async Task ReorderPrioritiesAsync_partial_list_throws_InvalidLogicalDeviceOperationException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ReorderPrioritiesAsync_partial_list_throws_InvalidLogicalDeviceOperationException));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var act = () => service.ReorderPrioritiesAsync(id, new[] { s1.Id });

        await act.Should().ThrowAsync<InvalidLogicalDeviceOperationException>();
    }

    [Fact]
    public async Task ReorderPrioritiesAsync_unknown_id_in_full_list_throws_InvalidLogicalDeviceOperationException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ReorderPrioritiesAsync_unknown_id_in_full_list_throws_InvalidLogicalDeviceOperationException));
        var service = CreateService(dbContext);
        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        var act = () => service.ReorderPrioritiesAsync(id, new[] { s1.Id, Guid.NewGuid() });

        await act.Should().ThrowAsync<InvalidLogicalDeviceOperationException>()
            .WithMessage("*Reorder list contains a source id that does not belong to this logical device.*");
    }

    [Fact]
    public async Task DismissMergeSuggestionAsync_unknown_id_throws_MergeSuggestionNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DismissMergeSuggestionAsync_unknown_id_throws_MergeSuggestionNotFoundException));
        var service = CreateService(dbContext);

        var act = () => service.DismissMergeSuggestionAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<MergeSuggestionNotFoundException>();
    }

    [Fact]
    public async Task RenameAsync_unknown_aggregate_throws_LogicalDeviceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(RenameAsync_unknown_aggregate_throws_LogicalDeviceNotFoundException));
        var service = CreateService(dbContext);

        var act = () => service.RenameAsync(Guid.NewGuid(), "New");

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task GetActiveSourceAsync_unknown_aggregate_throws_LogicalDeviceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetActiveSourceAsync_unknown_aggregate_throws_LogicalDeviceNotFoundException));
        var service = CreateService(dbContext);

        var act = () => service.GetActiveSourceAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task Service_uses_clock_for_mutation_timestamp()
    {
        var dbName = nameof(Service_uses_clock_for_mutation_timestamp);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Old", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        _clock.UtcNow = _now.AddHours(1);

        await service.RenameAsync(id, "New");

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var reloaded = await freshContext.LogicalDevices.SingleAsync(d => d.Id == id);
        reloaded.UpdatedAtUtc.Should().Be(_clock.UtcNow);
    }

    [Fact]
    public void ServiceCollection_resolves_ILogicalDeviceService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddDbContext<ReeveDbContext>(opt => opt.UseNpgsql("Host=127.0.0.1;Database=reeve;Username=reeve;Password=reeve"));
        services.AddSingleton<ISystemClock>(_clock);
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton<ICurrentUserAccessor>(_currentUserAccessor);
        services.AddSingleton<IAuthorizationService>(_authorizationService);
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Devices.ISourceRemovalNotifier>());
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddSingleton<IActiveSourceSwitches, RecordingSourceSwitches>();
        services.AddSingleton<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Plugins.Cluster.PluginConfig>>(new FakePluginConfigView());
        services.AddScoped<ILogicalDeviceService, LogicalDeviceService>();
        var provider = services.BuildServiceProvider();

        var service = provider.GetRequiredService<ILogicalDeviceService>();
        service.Should().BeOfType<LogicalDeviceService>();
    }

    [Fact]
    public async Task RemoveAsync_with_sources_deletes_device_and_cascades_sources_and_states()
    {
        var dbName = nameof(RemoveAsync_with_sources_deletes_device_and_cascades_sources_and_states);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var source = CreateSource("ext-1");
        var device = new LogicalDevice(id, "Light", "Bulb", null, source, _now);
        device.RecordSourceCapabilities(source.Id, new List<Reeve.Domain.Entities.DeviceCapabilityDto> { new("onoff", "On/Off", true) }, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();
        var sourceId = source.Id;

        await service.RemoveAsync(id);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.LogicalDevices.AnyAsync(d => d.Id == id)).Should().BeFalse();
        (await freshContext.DeviceSources.AnyAsync(s => s.Id == sourceId)).Should().BeFalse();
        (await freshContext.DeviceCurrentStates.AnyAsync(s => s.DeviceSourceId == sourceId)).Should().BeFalse();
    }

    [Fact]
    public async Task RemoveAsync_syncs_the_device_alert_after_the_removal_so_it_clears()
    {
        var dbName = nameof(RemoveAsync_syncs_the_device_alert_after_the_removal_so_it_clears);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var alerts = NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>();
        var service = CreateService(dbContext, deviceAlerts: alerts);
        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Bulb", null, CreateSource("ext-1"), _now));
        await dbContext.SaveChangesAsync();

        await service.RemoveAsync(id);

        await alerts.Received(1).SyncDevicesAsync(Arg.Is<IEnumerable<Guid>>(ids => ids.Single() == id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveAsync_lets_the_next_sweep_lift_the_hold_the_device_findings_caused()
    {
        var dbName = nameof(RemoveAsync_lets_the_next_sweep_lift_the_hold_the_device_findings_caused);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _now, null);
        await dbContext.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, userId, _now);
        dbContext.Automations.Add(automation);
        dbContext.AutomationHolds.Add(new AutomationHold(automation.Id, AutomationDisabledReasons.DeviceModel, "Missing", _now));
        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Bulb", null, CreateSource("ext-1"), _now));
        await dbContext.SaveChangesAsync();
        dbContext.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), id, "automation", automation.Id, "trigger:one",
            "device.capability.missing", "Missing", FindingSeverity.Error, null, _now));
        await dbContext.SaveChangesAsync();

        await service.RemoveAsync(id);

        await SweepHoldsAsync(dbName);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        AutomationRun.RunsNow(await freshContext.StoredAutomationAsync(automation.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task RemoveAsync_of_a_retired_device_lets_the_next_sweep_lift_the_hold_its_replaced_finding_caused()
    {
        var dbName = nameof(RemoveAsync_of_a_retired_device_lets_the_next_sweep_lift_the_hold_its_replaced_finding_caused);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _now, null);
        await dbContext.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, userId, _now);
        dbContext.Automations.Add(automation);
        dbContext.AutomationHolds.Add(new AutomationHold(automation.Id, AutomationDisabledReasons.DeviceModel, "Missing", _now));
        var source = CreateSource("retired-source", "Light");
        var retired = new LogicalDevice(Guid.NewGuid(), "Light", "Retired", null, source, _now);
        var replacement = LogicalDevice.RehomeSource(retired, source.Id, "Switch", null, Guid.NewGuid(), _now.AddTicks(1)).Target;
        dbContext.LogicalDevices.AddRange(retired, replacement);
        await dbContext.SaveChangesAsync();
        dbContext.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), retired.Id, "automation", automation.Id, "trigger:one",
            "device.replaced", "Replaced", FindingSeverity.Error, null, _now));
        await dbContext.SaveChangesAsync();

        retired.RetiredAtUtc.Should().NotBeNull();

        await service.RemoveAsync(retired.Id);

        await SweepHoldsAsync(dbName);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        AutomationRun.RunsNow(await freshContext.StoredAutomationAsync(automation.Id)).Should().BeTrue();
        (await freshContext.DeviceModelFindings.AsNoTracking().AnyAsync(f => f.DeviceId == retired.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Promote_reorder_and_policy_changes_are_not_model_changes()
    {
        var dbName = nameof(Promote_reorder_and_policy_changes_are_not_model_changes);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var gate = Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>();
        var service = CreateService(dbContext, modelGate: gate);
        var id = Guid.NewGuid();
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(id, "Light", "Device", null, s1, _now);
        device.AttachSource(s2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        await service.PromotePrimaryAsync(id, s2.Id);
        await service.ReorderPrioritiesAsync(id, new[] { s1.Id, s2.Id });
        await service.SetFailoverPolicyAsync(id, Reeve.Contracts.Devices.FailoverPolicy.Sticky);

        await gate.DidNotReceiveWithAnyArgs().ApplyAsync(default, default, default!, default);
        await gate.DidNotReceiveWithAnyArgs().ApplyRedescribeAsync(default, default!, default, default);
        await gate.DidNotReceiveWithAnyArgs().RecordSourceAttachedInTransactionAsync(default, default, default);
        await gate.DidNotReceiveWithAnyArgs().RecordSourceRemovedInTransactionAsync(default, default, default);
        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.DeviceModelEvents.CountAsync(e => e.DeviceId == id)).Should().Be(0);
        (await freshContext.DeviceModelJobs.CountAsync(j => j.DeviceId == id)).Should().Be(0);
    }

    [Fact]
    public async Task RemoveAsync_orphaned_device_with_zero_sources_succeeds()
    {
        var dbName = nameof(RemoveAsync_orphaned_device_with_zero_sources_succeeds);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        await dbContext.ArrangeByHandAsync(() => dbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO core.logical_devices
                ("Id", "DeviceType", "FriendlyName", "RoomId", "FailoverPolicy", "LastActiveSourceId", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES ({0}, 'Light', 'Orphan', NULL, 0, NULL, {1}, {1})
            """,
            id, _now));

        (await dbContext.LogicalDevices.AnyAsync(d => d.Id == id)).Should().BeTrue();
        (await dbContext.DeviceSources.CountAsync(s => EF.Property<Guid?>(s, "LogicalDeviceId") == id)).Should().Be(0);

        await service.RemoveAsync(id);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.LogicalDevices.AnyAsync(d => d.Id == id)).Should().BeFalse();
    }

    [Fact]
    public async Task RemoveAsync_unknown_id_throws_LogicalDeviceNotFoundException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(RemoveAsync_unknown_id_throws_LogicalDeviceNotFoundException));
        var service = CreateService(dbContext);

        var act = () => service.RemoveAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task RemoveAsync_without_devices_manage_throws_and_keeps_device()
    {
        var dbName = nameof(RemoveAsync_without_devices_manage_throws_and_keeps_device);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        _authorizationService.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { "devices.view", "devices.control" }));

        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        var act = () => service.RemoveAsync(id);

        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.LogicalDevices.AnyAsync(d => d.Id == id)).Should().BeTrue();
    }

    [Fact]
    public async Task RemoveAsync_sends_LogicalDeviceRemoved_notification()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(RemoveAsync_sends_LogicalDeviceRemoved_notification));
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        var service = CreateService(dbContext, notifier);

        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource(), _now));
        await dbContext.SaveChangesAsync();

        await service.RemoveAsync(id);

        await notifier.Received(1).NotifyLogicalDeviceRemovedAsync(
            Arg.Is<LogicalDeviceRemovedEvent>(e => e.LogicalDeviceId == id),
            Arg.Any<DeviceViewers?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveAsync_deletes_referencing_merge_suggestions()
    {
        var dbName = nameof(RemoveAsync_deletes_referencing_merge_suggestions);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var unrelatedA = Guid.NewGuid();
        var unrelatedB = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource("ext-1"), _now));
        await dbContext.SaveChangesAsync();
        dbContext.SeedLogicalDevices(other, unrelatedA, unrelatedB);

        var referencing = new MergeSuggestion(id, other, Reeve.Domain.Entities.MergeMatchKind.Ieee, "match-1", _now);
        var unrelated = new MergeSuggestion(unrelatedA, unrelatedB, Reeve.Domain.Entities.MergeMatchKind.Ieee, "match-2", _now);
        dbContext.MergeSuggestions.Add(referencing);
        dbContext.MergeSuggestions.Add(unrelated);
        await dbContext.SaveChangesAsync();
        var referencingId = referencing.Id;
        var unrelatedId = unrelated.Id;

        await service.RemoveAsync(id);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.MergeSuggestions.AnyAsync(s => s.Id == referencingId)).Should().BeFalse();
        (await freshContext.MergeSuggestions.AnyAsync(s => s.Id == unrelatedId)).Should().BeTrue();
    }

    [Fact]
    public async Task RemoveAsync_device_backing_a_utility_meter_is_rejected_and_deletes_nothing()
    {
        var dbName = nameof(RemoveAsync_device_backing_a_utility_meter_is_rejected_and_deletes_nothing);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Sensor", "Power meter source", null, CreateSource("ext-1", "Sensor"), _now));

        var meterId = Guid.NewGuid();
        var meter = new UtilityMeter(
            meterId, "Main power", UtilityType.Electricity, id, "power", "W",
            MeasurementKind.CumulativeCounter, null, null, true, null, _now);
        dbContext.UtilityMeters.Add(meter);
        await dbContext.SaveChangesAsync();

        var act = () => service.RemoveAsync(id);

        (await act.Should().ThrowAsync<LogicalDeviceRemoveRejectedException>())
            .Which.LogicalDeviceId.Should().Be(id);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.LogicalDevices.AnyAsync(d => d.Id == id)).Should().BeTrue();
        (await freshContext.UtilityMeters.AnyAsync(m => m.Id == meterId)).Should().BeTrue();
    }

    [Fact]
    public async Task RemoveAsync_second_delete_throws_LogicalDeviceNotFoundException()
    {
        var dbName = nameof(RemoveAsync_second_delete_throws_LogicalDeviceNotFoundException);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var id = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", "Device", null, CreateSource("ext-1"), _now));
        await dbContext.SaveChangesAsync();

        await service.RemoveAsync(id);

        var act = () => service.RemoveAsync(id);
        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await freshContext.LogicalDevices.AnyAsync(d => d.Id == id)).Should().BeFalse();
    }

    [Fact]
    public async Task MergeAsync_carries_source_channel_labels_onto_target()
    {
        var dbName = nameof(MergeAsync_carries_source_channel_labels_onto_target);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var targetId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Target", null, CreateSource("ext-target"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(sourceId, "Light", "Source", null, CreateSource("ext-source"), _now));
        dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), sourceId, "outlet.channels", 0, "Kitchen"));
        dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), sourceId, "outlet.channels", 1, "Pantry"));
        await dbContext.SaveChangesAsync();

        await service.MergeAsync(targetId, sourceId);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var targetRows = await freshContext.DeviceChannelLabels
            .Where(l => l.LogicalDeviceId == targetId)
            .ToListAsync();
        targetRows.Should().HaveCount(2);
        targetRows.Select(r => r.FriendlyName).Should().BeEquivalentTo(new[] { "Kitchen", "Pantry" });
        targetRows.Should().NotBeEmpty().And.OnlyContain(r => r.CapabilityKey == "outlet.channels");
        (await freshContext.DeviceChannelLabels.AnyAsync(l => l.LogicalDeviceId == sourceId)).Should().BeFalse();
    }

    [Fact]
    public async Task MergeAsync_target_wins_channel_label_collision()
    {
        var dbName = nameof(MergeAsync_target_wins_channel_label_collision);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var service = CreateService(dbContext);

        var targetId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Target", null, CreateSource("ext-target"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(sourceId, "Light", "Source", null, CreateSource("ext-source"), _now));
        dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), targetId, "outlet.channels", 1, "TargetName"));
        dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), sourceId, "outlet.channels", 1, "SourceName"));
        await dbContext.SaveChangesAsync();

        await service.MergeAsync(targetId, sourceId);

        using var freshContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var targetRows = await freshContext.DeviceChannelLabels
            .Where(l => l.LogicalDeviceId == targetId && l.CapabilityKey == "outlet.channels" && l.ChannelIndex == 1)
            .ToListAsync();
        targetRows.Should().ContainSingle();
        targetRows[0].FriendlyName.Should().Be("TargetName");
        (await freshContext.DeviceChannelLabels.AnyAsync(l => l.LogicalDeviceId == sourceId)).Should().BeFalse();
    }

    [Fact]
    public async Task MergeAsync_concurrent_colliding_label_insert_throws_DuplicateResourceException()
    {
        var dbName = nameof(MergeAsync_concurrent_colliding_label_insert_throws_DuplicateResourceException);
        using var seedContext = TestDbContextFactory.Create(dbName);

        var targetId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        seedContext.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Target", null, CreateSource("ext-target"), _now));
        seedContext.LogicalDevices.Add(new LogicalDevice(sourceId, "Light", "Source", null, CreateSource("ext-source"), _now));
        seedContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), sourceId, "outlet.channels", 1, "SourceName"));
        await seedContext.SaveChangesAsync();

        var connectionString = seedContext.Database.GetConnectionString()!;
        var interceptor = new CollidingLabelInsertInterceptor(connectionString, targetId);

        var interceptedOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(interceptor)
            .WithApplicationServices()
            .Options;
        using var interceptedContext = new ReeveDbContext(interceptedOptions);
        var service = CreateService(interceptedContext);

        var act = () => service.MergeAsync(targetId, sourceId);
        await act.Should().ThrowAsync<DuplicateResourceException>();
        interceptor.Fired.Should().BeTrue("the interceptor must have injected the concurrent colliding row");
    }

    private sealed class CollidingLabelInsertInterceptor : SaveChangesInterceptor
    {
        private readonly string _connectionString;
        private readonly Guid _targetId;

        public CollidingLabelInsertInterceptor(string connectionString, Guid targetId)
        {
            _connectionString = connectionString;
            _targetId = targetId;
        }

        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                var options = new DbContextOptionsBuilder<ReeveDbContext>()
                    .UseNpgsql(_connectionString)
                    .Options;
                await using var sideContext = new ReeveDbContext(options);
                sideContext.DeviceChannelLabels.Add(
                    new DeviceChannelLabel(Guid.NewGuid(), _targetId, "outlet.channels", 1, "ConcurrentName"));
                await sideContext.SaveChangesAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private DeviceSource CreateSource(string extId = "ext", string type = "Light")
        => new(Guid.NewGuid(), extId, type, "v1", _now);
}
