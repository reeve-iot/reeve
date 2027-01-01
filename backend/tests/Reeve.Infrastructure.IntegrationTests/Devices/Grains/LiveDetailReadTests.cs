using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveDetailReadTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task The_typed_device_detail_answers_the_state_only_the_grain_holds()
    {
        var (device, userId) = await ReportedAsync(TestLamps.Light(brightness: 70));
        await using var database = world.Database();

        var detail = await Devices(database, device).GetTypedDeviceAsync(userId, device.DeviceId);

        detail.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
    }

    [Fact]
    public async Task The_physical_device_detail_answers_the_state_only_the_grain_holds()
    {
        var (device, userId) = await ReportedAsync(TestLamps.Light(brightness: 70));
        await using var database = world.Database();
        var authorization = world.Authorization(database);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var service = new PhysicalDeviceService(
            database, world.Clock, accessor, authorization,
            TestAccessContexts.Create(database, authorization, accessor),
            LiveDeviceWorld.Plugin(device).Manager, TestSessionLoss.None(), world.States, PluginViews.Over(database));

        var detail = await service.GetPhysicalDeviceAsync(userId, device.SourceId);

        detail.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
    }

    [Fact]
    public async Task A_raw_write_accepts_an_unmapped_property_only_the_grain_knows()
    {
        var (device, userId) = await ReportedAsync(TestLamps.Light(vendorMode: "eco"));
        await using var database = world.Database();
        using var value = JsonDocument.Parse("\"boost\"");

        var response = await Devices(database, device).SetRawPropertiesAsync(
            userId, device.DeviceId, new Dictionary<string, JsonElement> { ["vendor_mode"] = value.RootElement });

        response.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
    }

    [Fact]
    public async Task The_detail_answers_every_field_of_a_device_from_its_settings_and_its_grain()
    {
        var device = await world.SeedAsync(
            TestLamps.Light(brightness: 10), TestLamps.Descriptor(), raw: """{"brightness":10}""", name: "Rich lamp");
        var userId = await world.SeedMemberAsync(name: "Owner");
        var roomId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var kind = Enum.GetValues<DeviceKind>()[0];
        await using var database = world.Database();
        database.Rooms.Add(new Room(roomId, SeedIds.HomeId, $"Room-{roomId:N}", 1, null, DeviceRows.Start));
        database.DeviceCapabilities.Add(new DeviceCapability(
            Guid.NewGuid(), device.DeviceId, "light.brightness", "Brightness", true, "percent", """["low","high"]"""));
        database.UserPresenceDevices.Add(new UserPresenceDevice(device.DeviceId, userId, kind, "Pocket"));
        await database.SaveChangesAsync();
        var tracked = await database.LogicalDevices.SingleAsync(found => found.Id == device.DeviceId);
        var later = DeviceRows.Start.AddSeconds(1);
        tracked.AssignRoom(roomId, later);
        tracked.SetFreshnessTtlSecondsOverride(600, later);
        tracked.SetExcludeFromAverageTemperature(true, later);
        tracked.SetBasicTilePreferences(new BasicTilePreferences("light.isOn", ["light.brightness"]), later);
        await database.SaveChangesAsync();
        await world.ReportAsync(
            device, TestLamps.Light(brightness: 70, vendorMode: "boost"), raw: """{"brightness":70}""");
        await world.Grain(device.DeviceId).FinishedAsync(new FinishedDeviceCommand(
            commandId, device.SourceId, userId, "light.isOn", "[]", CommandExecutionStatus.Accepted, null,
            DeviceRows.Start, DeviceRows.Start));
        var plugin = await database.PluginInstances.AsNoTracking().SingleAsync(row => row.Id == device.PluginInstanceId);

        var detail = await Devices(database, device).GetTypedDeviceAsync(userId, device.DeviceId);

        detail.Id.Should().Be(device.DeviceId);
        detail.SourceId.Should().Be(device.ExternalId);
        detail.FriendlyName.Should().Be("Rich lamp");
        detail.DeviceType.Should().Be("Light");
        detail.Availability.Should().Be("Online");
        detail.RoomId.Should().Be(roomId);
        detail.RoomName.Should().Be($"Room-{roomId:N}");
        (detail.CategoryId, detail.CategoryKey, detail.CategoryName).Should().Be((null, null, null));
        detail.CapturedAtUtc.Should().Be(LiveDeviceWorld.ReportedAt);
        detail.LastSeenAtUtc.Should().Be(LiveDeviceWorld.ReportedAt);
        detail.Freshness.Should().Be("fresh");
        detail.State!.Value.GetProperty("brightness").GetInt32().Should().Be(70);
        detail.IsControllable.Should().BeTrue();
        detail.Capabilities.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new DeviceCapabilityResponse("light.brightness", "Brightness", null, true, "percent", ["low", "high"]));
        detail.EffectiveAccess.Should().Match<EffectiveDeviceAccessResponse>(
            access => access.DeviceId == device.DeviceId && access.CanView && access.CanControl);
        detail.UnmappedProperties.Should().ContainSingle().Which.Key.Should().Be("vendor_mode");
        detail.RecentCommands.Should().ContainSingle().Which.Should().Match<DeviceCommandLogResponse>(
            command => command.Id == commandId && command.RequestedBy == "Owner" && command.Status == "Accepted");
        detail.AvailabilityDescriptor!.Capabilities.Select(capability => capability.Key)
            .Should().Equal(TestLamps.Descriptor().Capabilities.Select(capability => capability.Key));
        detail.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
        detail.PluginTypeId.Should().Be(plugin.PluginTypeId);
        detail.PluginDisplayName.Should().Be(plugin.DisplayName);
        detail.LocationSubject.Should().Be(new DeviceLocationSubject(userId, kind, "Pocket"));
        detail.FreshnessTtlSecondsOverride.Should().Be(600);
        detail.FreshnessTtlSecondsEffective.Should().Be(600);
        detail.RetiredAtUtc.Should().BeNull();
        detail.ReplacedByDeviceId.Should().BeNull();
        detail.ReplacementRemoved.Should().BeFalse();
        detail.BasicTilePreferences!.QuickAction.Should().Be("light.isOn");
        detail.ExcludeFromAverageTemperature.Should().BeTrue();
    }

    [Fact]
    public async Task A_source_the_grain_holds_no_state_for_shows_its_stored_times()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var userId = await world.SeedMemberAsync();
        await using var database = world.Database();
        await database.ArrangeByHandAsync(() => database.Database.ExecuteSqlAsync(
            $"""
            DELETE FROM core.device_last_reports WHERE device_source_id = {device.SourceId};
            DELETE FROM core.device_current_states WHERE device_source_id = {device.SourceId}
            """));
        (await world.Grain(device.DeviceId).ReadAsync([device.SourceId])).Sources.Should().BeEmpty();
        var seen = DeviceRows.Start.AddMinutes(2);
        database.DeviceCurrentStates.Add(new DeviceCurrentState(device.SourceId, null, seen, seen));
        await database.SaveChangesAsync();

        var detail = await Devices(database, device).GetTypedDeviceAsync(userId, device.DeviceId);

        detail.CapturedAtUtc.Should().Be(seen);
        detail.LastSeenAtUtc.Should().Be(seen);
        detail.State.Should().BeNull();
        detail.CanonicalState.Should().BeNull();
    }

    [Fact]
    public async Task The_bulk_read_and_the_single_read_answer_the_same_for_the_special_devices()
    {
        var userId = await world.SeedMemberAsync();
        var visible = await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor(), name: "Successor");
        var hidden = await world.SeedAsync(TestLamps.Light());
        var replaced = await world.SeedAsync(TestLamps.Light());
        var replacedByHidden = await world.SeedAsync(TestLamps.Light());
        var replacedByNothing = await world.SeedAsync(TestLamps.Light());
        var presence = await world.SeedAsync(TestLamps.Light());
        var descriptorOnly = await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor());
        var sourceless = await world.SeedAsync(TestLamps.Light());
        await using var database = world.Database();
        await RetireAsync(database, replaced, visible.DeviceId);
        await RetireAsync(database, replacedByHidden, hidden.DeviceId);
        await RetireAsync(database, replacedByNothing, null);
        database.DeviceAccessOverrides.Add(
            new DeviceAccessOverride(userId, hidden.DeviceId, DeviceAccessOverrideMode.Hidden, DeviceRows.Start));
        database.UserPresenceDevices.Add(
            new UserPresenceDevice(presence.DeviceId, userId, Enum.GetValues<DeviceKind>()[0], null));
        await database.SaveChangesAsync();
        await database.Database.ExecuteSqlAsync(
            $"UPDATE core.device_current_states SET typed_state_json = NULL WHERE device_source_id = {descriptorOnly.SourceId}");
        await database.DeviceSources.Where(source => source.Id == sourceless.SourceId).ExecuteDeleteAsync();
        SeededDevice[] special = [replaced, replacedByHidden, replacedByNothing, presence, descriptorOnly, sourceless];
        var service = Devices(database, visible);

        var bulk = await service.GetTypedDevicesBulkAsync(userId, [.. special.Select(device => device.DeviceId)]);

        bulk.Should().HaveCount(special.Length);
        foreach (var device in special)
        {
            var single = await service.GetTypedDeviceAsync(userId, device.DeviceId);
            Json(bulk.Single(detail => detail.Id == device.DeviceId)).Should().Be(Json(single));
        }

        var answers = bulk.ToDictionary(detail => detail.Id);
        answers[replaced.DeviceId].ReplacedByDeviceId.Should().Be(visible.DeviceId);
        answers[replaced.DeviceId].ReplacedByFriendlyName.Should().Be("Successor");
        answers[replacedByHidden.DeviceId].ReplacedByDeviceId.Should().BeNull();
        answers[replacedByHidden.DeviceId].ReplacementRemoved.Should().BeFalse();
        answers[replacedByNothing.DeviceId].ReplacementRemoved.Should().BeTrue();
        answers[presence.DeviceId].LocationSubject!.UserId.Should().Be(userId);
        answers[descriptorOnly.DeviceId].CanonicalState.Should().BeNull();
        answers[descriptorOnly.DeviceId].AvailabilityDescriptor.Should().NotBeNull();
        answers[sourceless.DeviceId].SourceId.Should().Be("unknown");
        answers[sourceless.DeviceId].PluginTypeId.Should().BeNull();
    }

    [Fact]
    public async Task The_bulk_read_leaves_out_hidden_unknown_and_out_of_scope_ids_and_orders_by_id()
    {
        var userId = await world.SeedMemberAsync();
        var seeded = new List<SeededDevice>();
        for (var index = 0; index < 5; index++)
        {
            seeded.Add(await world.SeedAsync(TestLamps.Light()));
        }

        var hidden = seeded[0];
        var outside = seeded[1];
        await using var database = world.Database();
        database.DeviceAccessOverrides.Add(
            new DeviceAccessOverride(userId, hidden.DeviceId, DeviceAccessOverrideMode.Hidden, DeviceRows.Start));
        await database.SaveChangesAsync();
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns(new ClaimsPrincipal(new ClaimsIdentity("pat")));
        var scope = Substitute.For<IAuthorizationService>();
        scope.FilterDevicesWithinPatScopeAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlySet<Guid>)call.Arg<IReadOnlyCollection<Guid>>()
                .Where(id => id != outside.DeviceId).ToHashSet());
        var service = TestDeviceServices.Create(
            database, world.Clock, authorization: scope, accessor: accessor, liveStates: world.States);
        Guid[] asked = [.. seeded.Select(device => device.DeviceId), Guid.NewGuid()];

        var bulk = await service.GetTypedDevicesBulkAsync(userId, [.. asked.OrderDescending()]);

        bulk.Select(detail => detail.Id).Should().Equal(seeded.Skip(2).Select(device => device.DeviceId).Order());
    }

    [Fact]
    public async Task A_token_limited_to_rooms_is_not_told_the_replacement_its_user_may_see()
    {
        var userId = await world.SeedMemberAsync();
        var retired = await world.SeedAsync(TestLamps.Light());
        var successor = await world.SeedAsync(TestLamps.Light(), name: "Successor");
        var roomId = Guid.NewGuid();
        await using var database = world.Database();
        database.Rooms.Add(new Room(roomId, SeedIds.HomeId, $"Room-{roomId:N}", 1, null, DeviceRows.Start));
        await database.SaveChangesAsync();
        (await database.LogicalDevices.SingleAsync(found => found.Id == retired.DeviceId))
            .AssignRoom(roomId, DeviceRows.Start.AddSeconds(1));
        await database.SaveChangesAsync();
        await RetireAsync(database, retired, successor.DeviceId);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var authorization = new AuthorizationService(
            database, AccessViews.Over(database), HomeConfigs.Over(database), world.Clock,
            currentUserAccessor: accessor,
            patScopeFilter: new PatScopeFilter(database, Substitute.For<IAuditWriter>()));
        var service = TestDeviceServices.Create(
            database, world.Clock, authorization: authorization, accessor: accessor, liveStates: world.States);
        var ofRooms = Token(userId, new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = [roomId] });
        var unlimited = Token(userId, null);

        accessor.Principal.Returns(ofRooms);
        var single = await service.GetTypedDeviceAsync(userId, retired.DeviceId);
        var joined = await service.GetTypedDevicesBulkAsync(userId, [retired.DeviceId, successor.DeviceId]);

        foreach (var detail in new[] { single, joined.Should().ContainSingle().Subject })
        {
            detail.Id.Should().Be(retired.DeviceId);
            detail.ReplacedByDeviceId.Should().BeNull();
            detail.ReplacedByFriendlyName.Should().BeNull();
            detail.ReplacementRemoved.Should().BeFalse();
            Json(detail).Should().NotContain(successor.DeviceId.ToString()).And.NotContain("Successor");
        }

        accessor.Principal.Returns(unlimited);
        single = await service.GetTypedDeviceAsync(userId, retired.DeviceId);
        joined = await service.GetTypedDevicesBulkAsync(userId, [retired.DeviceId, successor.DeviceId]);

        foreach (var detail in new[] { single, joined.Single(found => found.Id == retired.DeviceId) })
        {
            detail.ReplacedByDeviceId.Should().Be(successor.DeviceId);
            detail.ReplacedByFriendlyName.Should().Be("Successor");
            detail.ReplacementRemoved.Should().BeFalse();
        }
    }

    private static ClaimsPrincipal Token(Guid userId, PatDeviceFilter? devices)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()),
            new(AuthenticationConstants.PermissionsClaim, PermissionCodes.DevicesView),
        ];
        if (devices is not null)
        {
            claims.Add(new Claim(
                PatScopeClaims.ScopeJsonClaim, PatScopeJson.Serialize(new PatScope(PatPermissionFilter.Wildcard, devices))));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, PatAuthenticationDefaults.SchemeName));
    }

    private static string Json(TypedDeviceDetailResponse detail) =>
        JsonSerializer.Serialize(detail, JsonSerializerOptions.Web);

    private static Task<int> RetireAsync(ReeveDbContext database, SeededDevice device, Guid? replacement) =>
        database.LogicalDevices.Where(found => found.Id == device.DeviceId).ExecuteUpdateAsync(update => update
            .SetProperty(found => found.RetiredAtUtc, (DateTimeOffset?)DeviceRows.Start)
            .SetProperty(found => found.ReplacedByDeviceId, replacement));

    private DeviceService Devices(ReeveDbContext database, SeededDevice device) =>
        world.DeviceService(database, LiveDeviceWorld.Plugin(device).Manager, world.States);

    private async Task<(SeededDevice Device, Guid UserId)> ReportedAsync(
        Contracts.Devices.Canonical.LightDevice held)
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await world.ReportAsync(device, held);
        return (device, await world.SeedMemberAsync());
    }
}
