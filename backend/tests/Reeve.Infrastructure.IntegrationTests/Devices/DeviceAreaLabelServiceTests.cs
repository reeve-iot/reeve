using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceAreaLabelServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);

    private sealed record Arrangement(ReeveDbContext Db, DeviceAreaLabelService Service, Guid AdminId, Guid MemberId, Guid VacuumId, Guid OtherVacuumId);

    private static async Task<Arrangement> ArrangeAsync(string name)
    {
        var db = await TestDbContextFactory.CreateAsync($"{name}-{Guid.NewGuid():N}");
        var clock = new TestClock(Now);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var authz = new AuthorizationService(
            db, AccessViews.Over(db), HomeConfigs.Over(db), clock, currentUserAccessor: accessor, patScopeFilter: new PatScopeFilter(db, Substitute.For<IAuditWriter>()));

        var admin = new User(Guid.NewGuid(), "admin-areas", "Admin", "admin-areas@example.com", UserStatus.Active, false);
        var member = new User(Guid.NewGuid(), "member-areas", "Member", "member-areas@example.com", UserStatus.Active, false);
        db.Users.AddRange(admin, member);
        db.UserRoles.Add(new UserRole(admin.Id, SeedIds.AdministratorRoleId, Now));
        db.UserRoles.Add(new UserRole(member.Id, SeedIds.HouseholdMemberRoleId, Now));

        var vacuumId = Guid.NewGuid();
        var otherVacuumId = Guid.NewGuid();
        var vacuum = LogicalDeviceTestBuilder.AddLogicalDevice(db, vacuumId, "0xVAC00001", "Vacuum", "Vacuum", null, DeviceAvailability.Online, Now);
        var otherVacuum = LogicalDeviceTestBuilder.AddLogicalDevice(db, otherVacuumId, "0xVAC00002", "Upstairs vacuum", "Vacuum", null, DeviceAvailability.Online, Now);
        ReportAreas(db, vacuum, "Area 11001", "Area 11002", "Hall");
        ReportAreas(db, otherVacuum, "Area 11001");
        await db.SaveChangesAsync();

        var service = new DeviceAreaLabelService(db, authz, TestAccessContexts.Create(db, authz, accessor), clock);
        return new Arrangement(db, service, admin.Id, member.Id, vacuumId, otherVacuumId);
    }

    private static void ReportAreas(ReeveDbContext db, LogicalDevice device, params string[] areas)
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Vacuum,
            [new CapabilityAvailability("vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, "Selected areas", AllowedTokens: areas)]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            device.Sources.Single().Id, null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
    }

    private static SetDeviceAreaLabelRequest Name(string areaId, string? label) => new(areaId, label);

    [Fact]
    public async Task A_named_area_is_read_back_and_other_areas_stay_unnamed()
    {
        var a = await ArrangeAsync(nameof(A_named_area_is_read_back_and_other_areas_stay_unnamed));
        using var _ = a.Db;

        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "  Kitchen  "));
        var labels = await a.Service.GetAsync(a.AdminId, a.VacuumId);

        labels.Labels.Should().Equal(new Dictionary<string, string> { ["Area 11001"] = "Kitchen" });
    }

    [Fact]
    public async Task A_manager_hidden_from_the_vacuum_cannot_name_its_areas()
    {
        var a = await ArrangeAsync(nameof(A_manager_hidden_from_the_vacuum_cannot_name_its_areas));
        using var _ = a.Db;
        a.Db.DeviceAccessOverrides.Add(new DeviceAccessOverride(a.AdminId, a.VacuumId, DeviceAccessOverrideMode.Hidden, Now));
        await a.Db.SaveChangesAsync();

        await a.Service.Invoking(s => s.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen")))
            .Should().ThrowAsync<DeviceNotFoundException>();
        (await a.Service.SetAsync(a.AdminId, a.OtherVacuumId, Name("Area 11001", "Kitchen"))).Labels.Should().ContainKey("Area 11001");
    }

    [Fact]
    public async Task Naming_an_area_again_replaces_its_name_and_a_blank_name_clears_it()
    {
        var a = await ArrangeAsync(nameof(Naming_an_area_again_replaces_its_name_and_a_blank_name_clears_it));
        using var _ = a.Db;

        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen"));
        var renamed = await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Pantry"));
        renamed.Labels.Should().Equal(new Dictionary<string, string> { ["Area 11001"] = "Pantry" });

        var cleared = await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "   "));
        cleared.Labels.Should().BeEmpty();
        (await a.Db.DeviceAreaLabels.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Clearing_an_area_that_was_never_named_is_not_an_error()
    {
        var a = await ArrangeAsync(nameof(Clearing_an_area_that_was_never_named_is_not_an_error));
        using var _ = a.Db;

        var result = await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", null));

        result.Labels.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_devices_keep_their_own_names_for_the_same_area_id()
    {
        var a = await ArrangeAsync(nameof(Two_devices_keep_their_own_names_for_the_same_area_id));
        using var _ = a.Db;

        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen"));
        await a.Service.SetAsync(a.AdminId, a.OtherVacuumId, Name("Area 11001", "Landing"));

        (await a.Service.GetAsync(a.AdminId, a.VacuumId)).Labels["Area 11001"].Should().Be("Kitchen");
        (await a.Service.GetAsync(a.AdminId, a.OtherVacuumId)).Labels["Area 11001"].Should().Be("Landing");
    }

    [Fact]
    public async Task A_name_stays_stored_and_can_be_cleared_after_the_device_stops_reporting_the_area()
    {
        var a = await ArrangeAsync(nameof(A_name_stays_stored_and_can_be_cleared_after_the_device_stops_reporting_the_area));
        using var _ = a.Db;
        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen"));
        var vacuum = await a.Db.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == a.VacuumId);
        var sourceId = vacuum.Sources.Single().Id;
        await a.Db.ArrangeByHandAsync(() => a.Db.Database.ExecuteSqlAsync($"DELETE FROM core.device_current_states WHERE device_source_id = {sourceId}"));
        a.Db.ChangeTracker.Clear();
        ReportAreas(a.Db, vacuum, "Area 11002");
        await a.Db.SaveChangesAsync();

        (await a.Service.GetAsync(a.AdminId, a.VacuumId)).Labels.Should().ContainKey("Area 11001");
        var renamed = () => a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Pantry"));
        await renamed.Should().ThrowAsync<ArgumentException>();

        var cleared = await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", null));
        cleared.Labels.Should().BeEmpty();
    }

    [Fact]
    public async Task An_area_the_device_does_not_report_cannot_be_named()
    {
        var a = await ArrangeAsync(nameof(An_area_the_device_does_not_report_cannot_be_named));
        using var _ = a.Db;

        var act = () => a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 99999", "Garage"));

        await act.Should().ThrowAsync<ArgumentException>();
        (await a.Db.DeviceAreaLabels.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_area_id_is_matched_exactly_and_never_trimmed()
    {
        var a = await ArrangeAsync(nameof(An_area_id_is_matched_exactly_and_never_trimmed));
        using var _ = a.Db;

        var act = () => a.Service.SetAsync(a.AdminId, a.VacuumId, Name(" Hall ", "Entrance"));

        await act.Should().ThrowAsync<ArgumentException>();
        (await a.Db.DeviceAreaLabels.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Only_a_change_of_name_is_audited()
    {
        var a = await ArrangeAsync(nameof(Only_a_change_of_name_is_audited));
        using var _ = a.Db;
        Task<int> Audited() => a.Db.AuditEntries.CountAsync(entry => entry.EventType == "devices.area-label.updated");

        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", null));
        (await Audited()).Should().Be(0);

        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen"));
        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", " Kitchen "));
        (await Audited()).Should().Be(1);

        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", null));
        (await Audited()).Should().Be(2);
    }

    [Fact]
    public async Task A_caller_with_only_a_view_override_reads_the_names()
    {
        var a = await ArrangeAsync(nameof(A_caller_with_only_a_view_override_reads_the_names));
        using var _ = a.Db;
        var guest = new User(Guid.NewGuid(), "guest-areas", "Guest", "guest-areas@example.com", UserStatus.Active, false);
        a.Db.Users.Add(guest);
        a.Db.DeviceAccessOverrides.Add(new DeviceAccessOverride(guest.Id, a.VacuumId, DeviceAccessOverrideMode.ViewOnly, Now));
        await a.Db.SaveChangesAsync();
        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen"));

        (await a.Service.GetAsync(guest.Id, a.VacuumId)).Labels["Area 11001"].Should().Be("Kitchen");
    }

    [Fact]
    public async Task Removing_the_device_removes_its_area_names()
    {
        var a = await ArrangeAsync(nameof(Removing_the_device_removes_its_area_names));
        using var _ = a.Db;
        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen"));

        await a.Db.LogicalDevices.Where(device => device.Id == a.VacuumId).ExecuteDeleteAsync();

        (await a.Db.DeviceAreaLabels.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_caller_without_the_manage_permission_cannot_name_an_area()
    {
        var a = await ArrangeAsync(nameof(A_caller_without_the_manage_permission_cannot_name_an_area));
        using var _ = a.Db;

        var act = () => a.Service.SetAsync(a.MemberId, a.VacuumId, Name("Area 11001", "Kitchen"));

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        (await a.Db.DeviceAreaLabels.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_caller_without_the_manage_permission_cannot_clear_a_name()
    {
        var a = await ArrangeAsync(nameof(A_caller_without_the_manage_permission_cannot_clear_a_name));
        using var _ = a.Db;
        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen"));

        var act = () => a.Service.SetAsync(a.MemberId, a.VacuumId, Name("Area 11001", null));

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        (await a.Service.GetAsync(a.AdminId, a.VacuumId)).Labels.Should().ContainKey("Area 11001");
    }

    [Fact]
    public async Task A_caller_who_may_view_the_device_reads_the_names_without_being_able_to_change_them()
    {
        var a = await ArrangeAsync(nameof(A_caller_who_may_view_the_device_reads_the_names_without_being_able_to_change_them));
        using var _ = a.Db;
        await a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kitchen"));

        (await a.Service.GetAsync(a.MemberId, a.VacuumId)).Labels["Area 11001"].Should().Be("Kitchen");
    }

    [Fact]
    public async Task A_caller_who_may_not_view_the_device_cannot_read_its_names()
    {
        var a = await ArrangeAsync(nameof(A_caller_who_may_not_view_the_device_cannot_read_its_names));
        using var _ = a.Db;
        a.Db.DeviceAccessOverrides.Add(new DeviceAccessOverride(a.MemberId, a.VacuumId, DeviceAccessOverrideMode.Hidden, Now));
        await a.Db.SaveChangesAsync();

        var act = () => a.Service.GetAsync(a.MemberId, a.VacuumId);

        await act.Should().ThrowAsync<DeviceNotFoundException>();
        (await a.Service.GetAsync(a.MemberId, a.OtherVacuumId)).Labels.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_device_is_not_found()
    {
        var a = await ArrangeAsync(nameof(An_unknown_device_is_not_found));
        using var _ = a.Db;

        var act = () => a.Service.SetAsync(a.AdminId, Guid.NewGuid(), Name("Area 11001", "Kitchen"));

        await act.Should().ThrowAsync<DeviceNotFoundException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_area_id_is_refused(string areaId)
    {
        var a = await ArrangeAsync($"{nameof(A_blank_area_id_is_refused)}{areaId.Length}");
        using var _ = a.Db;

        var act = () => a.Service.SetAsync(a.AdminId, a.VacuumId, Name(areaId, "Kitchen"));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_name_with_a_control_character_or_over_the_length_limit_is_refused()
    {
        var a = await ArrangeAsync(nameof(A_name_with_a_control_character_or_over_the_length_limit_is_refused));
        using var _ = a.Db;

        var control = () => a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", "Kit\nchen"));
        var tooLong = () => a.Service.SetAsync(a.AdminId, a.VacuumId, Name("Area 11001", new string('x', 201)));

        await control.Should().ThrowAsync<ArgumentException>();
        await tooLong.Should().ThrowAsync<ArgumentException>();
        (await a.Db.DeviceAreaLabels.CountAsync()).Should().Be(0);
    }
}
