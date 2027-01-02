using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Dashboard;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Dashboard;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DashboardServiceTests
{
    [Fact]
    public async Task GetUserDashboards_ReturnsOnlyOwnDashboards()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUserDashboards_ReturnsOnlyOwnDashboards));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user1 = await CreateUserAsync(dbContext, "user1", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var user2 = await CreateUserAsync(dbContext, "user2", SeedIds.HouseholdMemberRoleId, clock.UtcNow);

        dbContext.UserDashboards.Add(new UserDashboard(Guid.NewGuid(), user1.Id, "D1", "{}", 0, clock.UtcNow));
        dbContext.UserDashboards.Add(new UserDashboard(Guid.NewGuid(), user2.Id, "D2", "{}", 0, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        var result = await service.GetUserDashboardsAsync(user1.Id);

        result.Should().HaveCount(1);
        result.Single().Name.Should().Be("D1");
    }

    [Fact]
    public async Task CreateUserDashboard_PersistsAndReturnsResponse()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateUserDashboard_PersistsAndReturnsResponse));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        var response = await service.CreateUserDashboardAsync(user.Id, new CreateUserDashboardRequest("New Dashboard", "{\"widgets\":[]}"));

        response.Name.Should().Be("New Dashboard");
        response.DefinitionJson.Should().Be("{\"widgets\":[]}");
        dbContext.UserDashboards.Should().Contain(d => d.Id == response.Id && d.UserId == user.Id);
    }

    [Fact]
    public async Task UpdateUserDashboard_ThrowsNotFound_WhenDoesNotExist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserDashboard_ThrowsNotFound_WhenDoesNotExist));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        var action = () => service.UpdateUserDashboardAsync(user.Id, Guid.NewGuid(), new UpdateUserDashboardRequest("Updated", "{}", 0));

        await action.Should().ThrowAsync<DashboardNotFoundException>();
    }

    [Fact]
    public async Task UpdateUserDashboard_ThrowsAccessDenied_WhenWrongUser()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserDashboard_ThrowsAccessDenied_WhenWrongUser));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user1 = await CreateUserAsync(dbContext, "user1", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var user2 = await CreateUserAsync(dbContext, "user2", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var dashboard = new UserDashboard(Guid.NewGuid(), user1.Id, "D1", "{}", 0, clock.UtcNow);
        dbContext.UserDashboards.Add(dashboard);
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        var action = () => service.UpdateUserDashboardAsync(user2.Id, dashboard.Id, new UpdateUserDashboardRequest("Updated", "{}", 0));

        await action.Should().ThrowAsync<DashboardAccessDeniedException>();
    }

    [Fact]
    public async Task DeleteUserDashboard_RemovesEntity()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUserDashboard_RemovesEntity));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var dashboard = new UserDashboard(Guid.NewGuid(), user.Id, "D1", "{}", 0, clock.UtcNow);
        dbContext.UserDashboards.Add(dashboard);
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        await service.DeleteUserDashboardAsync(user.Id, dashboard.Id);

        dbContext.UserDashboards.Should().NotContain(d => d.Id == dashboard.Id);
    }

    [Fact]
    public async Task Setting_a_default_shared_dashboard_leaves_it_the_only_default()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Setting_a_default_shared_dashboard_leaves_it_the_only_default));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var d1 = new SharedDashboard(Guid.NewGuid(), "D1", "{}", true, clock.UtcNow);
        var d2 = new SharedDashboard(Guid.NewGuid(), "D2", "{}", false, clock.UtcNow);
        var d3 = new SharedDashboard(Guid.NewGuid(), "D3", "{}", true, clock.UtcNow);
        dbContext.SharedDashboards.AddRange(d1, d2, d3);
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        await service.SetDefaultSharedDashboardAsync(d2.Id);

        dbContext.SharedDashboards.AsNoTracking().Where(d => d.IsDefault).Select(d => d.Id).Should().Equal(d2.Id);
    }

    [Fact]
    public async Task A_new_order_of_tabs_leaves_the_tab_that_did_not_move_as_it_was()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_new_order_of_tabs_leaves_the_tab_that_did_not_move_as_it_was));
        var created = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, created);
        var still = new UserDashboard(Guid.NewGuid(), user.Id, "Still", "{}", 0, created);
        var moved = new UserDashboard(Guid.NewGuid(), user.Id, "Moved", "{}", 1, created);
        dbContext.UserDashboards.AddRange(still, moved);
        await dbContext.SaveChangesAsync();
        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            new TestClock(created.AddDays(1)));

        await service.UpdateTabConfigAsync(user.Id, new UpdateTabConfigRequest(
            [new TabEntryDto(still.Id, DashboardType.Personal, 0), new TabEntryDto(moved.Id, DashboardType.Personal, 2)]));

        var stored = await dbContext.UserDashboards.AsNoTracking().ToDictionaryAsync(d => d.Id);
        stored[still.Id].UpdatedAtUtc.Should().Be(created);
        stored[moved.Id].SortOrder.Should().Be(2);
        stored[moved.Id].UpdatedAtUtc.Should().Be(created.AddDays(1));
    }

    [Fact]
    public async Task GetTabConfig_AutoInitialisesWithDefaultSharedDashboard()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTabConfig_AutoInitialisesWithDefaultSharedDashboard));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var defaultShared = new SharedDashboard(Guid.NewGuid(), "Default", "{}", true, clock.UtcNow);
        dbContext.SharedDashboards.Add(defaultShared);
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        var result = await service.GetTabConfigAsync(user.Id, includeShared: true);

        result.Should().ContainSingle(t => t.DashboardId == defaultShared.Id && t.DashboardType == DashboardType.Shared);
        dbContext.UserPinnedDashboards.Should().Contain(p => p.UserId == user.Id && p.SharedDashboardId == defaultShared.Id);
    }

    [Fact]
    public async Task GetTabConfig_without_shared_dashboards_lists_only_personal_tabs_and_pins_nothing()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetTabConfig_without_shared_dashboards_lists_only_personal_tabs_and_pins_nothing));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.GuestRoleId, clock.UtcNow);
        var defaultShared = new SharedDashboard(Guid.NewGuid(), "Default", "{}", true, clock.UtcNow);
        var pinnedEarlier = new SharedDashboard(Guid.NewGuid(), "Pinned earlier", "{}", false, clock.UtcNow);
        dbContext.SharedDashboards.AddRange(defaultShared, pinnedEarlier);
        dbContext.UserPinnedDashboards.Add(new UserPinnedDashboard(user.Id, pinnedEarlier.Id, 0));
        await dbContext.SaveChangesAsync();

        var result = await new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock).GetTabConfigAsync(user.Id, includeShared: false);

        result.Should().BeEmpty();
        dbContext.UserPinnedDashboards.Should().NotContain(p => p.UserId == user.Id && p.SharedDashboardId == defaultShared.Id);
    }

    [Fact]
    public async Task PinSharedDashboard_AddsPinnedEntry()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(PinSharedDashboard_AddsPinnedEntry));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var shared = new SharedDashboard(Guid.NewGuid(), "Shared", "{}", false, clock.UtcNow);
        dbContext.SharedDashboards.Add(shared);
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        await service.PinSharedDashboardAsync(user.Id, new PinSharedDashboardRequest(shared.Id));

        dbContext.UserPinnedDashboards.Should().Contain(p => p.UserId == user.Id && p.SharedDashboardId == shared.Id);
    }

    [Fact]
    public async Task UnpinSharedDashboard_RemovesPinnedEntry()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UnpinSharedDashboard_RemovesPinnedEntry));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var shared = new SharedDashboard(Guid.NewGuid(), "Shared", "{}", false, clock.UtcNow);
        var pinned = new UserPinnedDashboard(user.Id, shared.Id, 0);
        dbContext.SharedDashboards.Add(shared);
        dbContext.UserPinnedDashboards.Add(pinned);
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        await service.UnpinSharedDashboardAsync(user.Id, shared.Id);

        dbContext.UserPinnedDashboards.Should().NotContain(p => p.UserId == user.Id && p.SharedDashboardId == shared.Id);
    }

    [Fact]
    public async Task PublishUserDashboard_Throws_WhenDefinitionContainsDangerousUrlScheme()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(PublishUserDashboard_Throws_WhenDefinitionContainsDangerousUrlScheme));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var maliciousDefinition = "{\"widgets\":[{\"type\":\"link\",\"href\":\"javascript:alert(1)\"}]}";
        var dashboard = new UserDashboard(Guid.NewGuid(), user.Id, "Evil", maliciousDefinition, 0, clock.UtcNow);
        dbContext.UserDashboards.Add(dashboard);
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        var action = () => service.PublishUserDashboardAsync(user.Id, dashboard.Id);

        await action.Should().ThrowAsync<ArgumentException>();
        dbContext.SharedDashboards.Should().NotContain(d => d.Name == "Evil",
            because: "a dashboard with a dangerous URL scheme must not be promoted to shared");
    }

    [Fact]
    public async Task PublishUserDashboard_Succeeds_WhenDefinitionUrlsAreSafe()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(PublishUserDashboard_Succeeds_WhenDefinitionUrlsAreSafe));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var safeDefinition = "{\"widgets\":[{\"type\":\"link\",\"href\":\"https://example.com\"}]}";
        var dashboard = new UserDashboard(Guid.NewGuid(), user.Id, "Safe", safeDefinition, 0, clock.UtcNow);
        dbContext.UserDashboards.Add(dashboard);
        await dbContext.SaveChangesAsync();

        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        var response = await service.PublishUserDashboardAsync(user.Id, dashboard.Id);

        response.Name.Should().Be("Safe");
        response.DefinitionJson.Should().Be(safeDefinition);
        dbContext.SharedDashboards.Should().Contain(d => d.Id == response.Id);
    }

    [Fact]
    public async Task GetSharedDashboards_reports_widgets_whose_device_or_helper_was_removed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetSharedDashboards_reports_widgets_whose_device_or_helper_was_removed));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "owner", SeedIds.AdministratorRoleId, clock.UtcNow);
        var liveDevice = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, liveDevice, "0xDDDD0001", "Live Light", "Light", null, DeviceAvailability.Online, clock.UtcNow);
        var liveHelper = new Helper(Guid.NewGuid(), HelperType.Boolean, $"h{Guid.NewGuid():N}", "Away", "false", "{}", null, user.Id, clock.UtcNow);
        dbContext.Helpers.Add(liveHelper);
        var removedDevice = Guid.NewGuid();
        var removedHelper = Guid.NewGuid();
        var dashboard = new SharedDashboard(Guid.NewGuid(), "Hall", Definition(
            ("device", "deviceId", liveDevice), ("device", "deviceId", removedDevice),
            ("helperBoolean", "helperId", liveHelper.Id), ("helperCounter", "helperId", removedHelper)), false, clock.UtcNow);
        dbContext.SharedDashboards.Add(dashboard);
        await dbContext.SaveChangesAsync();

        var result = (await new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock).GetSharedDashboardsAsync()).Single(item => item.Id == dashboard.Id);

        result.MissingReferences.Select(item => (item.Kind, item.TargetId)).Should().BeEquivalentTo(new[]
        {
            ("device", removedDevice), ("helper", removedHelper),
        });
        result.MissingReferences.Should().NotBeEmpty().And.OnlyContain(item => item.Location.StartsWith("widget:"));
    }

    [Fact]
    public async Task GetUserDashboards_reports_a_widget_whose_device_was_removed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUserDashboards_reports_a_widget_whose_device_was_removed));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var user = await CreateUserAsync(dbContext, "user", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var removedDevice = Guid.NewGuid();
        dbContext.UserDashboards.Add(new UserDashboard(Guid.NewGuid(), user.Id, "Mine", Definition(("device", "deviceId", removedDevice)), 0, clock.UtcNow));
        dbContext.UserDashboards.Add(new UserDashboard(Guid.NewGuid(), user.Id, "Empty", "{}", 1, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var result = await new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock).GetUserDashboardsAsync(user.Id);

        result.Single(item => item.Name == "Mine").MissingReferences.Should().ContainSingle()
            .Which.Should().Be(new MissingReferenceResponse("widget:root/root-container/w0", "device", removedDevice));
        result.Single(item => item.Name == "Empty").MissingReferences.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_dashboard_save_response_names_a_widget_whose_device_was_removed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Every_dashboard_save_response_names_a_widget_whose_device_was_removed));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var definition = Definition(("device", "deviceId", Guid.NewGuid()));
        var service = new DashboardService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock);

        var created = await service.CreateUserDashboardAsync(admin.Id, new CreateUserDashboardRequest("Mine", definition));
        var updated = await service.UpdateUserDashboardAsync(admin.Id, created.Id, new UpdateUserDashboardRequest("Mine", definition, 0));
        var published = await service.PublishUserDashboardAsync(admin.Id, created.Id);
        var shared = await service.CreateSharedDashboardAsync(new CreateSharedDashboardRequest("Hall", definition));
        var sharedUpdated = await service.UpdateSharedDashboardAsync(shared.Id, new UpdateSharedDashboardRequest("Hall", definition));

        new[] { created.MissingReferences, updated.MissingReferences, published.MissingReferences, shared.MissingReferences, sharedUpdated.MissingReferences }
            .Should().NotBeEmpty().And.AllSatisfy(missing => missing.Should().ContainSingle().Which.Kind.Should().Be("device"));
    }

    private static string Definition(params (string Type, string Property, Guid Id)[] widgets) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            rootContainer = new
            {
                id = "root-container",
                widgets = widgets.Select((widget, index) => new Dictionary<string, object>
                {
                    ["id"] = $"w{index}", ["type"] = widget.Type, [widget.Property] = widget.Id.ToString(),
                }).ToArray(),
            },
        });

    private static async Task<User> CreateUserAsync(ReeveDbContext dbContext, string userName, Guid roleId, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, roleId == SeedIds.AdministratorRoleId);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, roleId, assignedAtUtc));
        await dbContext.SaveChangesAsync();
        return user;
    }
}
