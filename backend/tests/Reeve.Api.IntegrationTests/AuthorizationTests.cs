using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AuthorizationTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public AuthorizationTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    [Fact]
    public async Task UView_ListHelpers_Returns403()
    {
        await AsPersonaAsync(PersonaKind.UView);

        var response = await client.GetAsync("/api/helpers");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_view has neither helpers.manage nor dashboards.view — GET /api/helpers must be 403");
    }

    [Fact]
    public async Task UView_GetHelperById_Returns403()
    {
        await AsPersonaAsync(PersonaKind.UView);

        var response = await client.GetAsync($"/api/helpers/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_view has neither helpers.manage nor dashboards.view — GET /api/helpers/{id} must be 403");
    }

    [Fact]
    public async Task UView_CreateHelper_Returns403()
    {
        await AsPersonaAsync(PersonaKind.UView);

        var req = new CreateHelperRequest("Boolean", "helper_flag", "Flag", "false", "{}", null);
        var response = await client.PostAsJsonAsync("/api/helpers", req);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_view lacks helpers.manage — POST /api/helpers must be 403");
    }

    [Fact]
    public async Task UView_UpdateHelper_Returns403_AndHelperIsUntouched()
    {
        var helperId = await SeedHelperAsync("helper_readonly_bool", "Read-Only", "false");

        await AsPersonaAsync(PersonaKind.UView);

        var req = new UpdateHelperRequest("TAMPERED VALUE", "{}");
        var putResponse = await client.PutAsJsonAsync($"/api/helpers/{helperId}", req);

        putResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_view lacks helpers.manage — PUT /api/helpers/{id} must be 403");

        await AsPersonaAsync(PersonaKind.HelperAdmin);
        var getResponse = await client.GetAsync($"/api/helpers/{helperId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = await getResponse.Content.ReadFromJsonAsync<HelperDto>();
        dto!.DisplayName.Should().Be("Read-Only",
            "the PUT was 403 so the display name must remain unchanged");
    }

    [Fact]
    public async Task UView_DeleteHelper_Returns403_AndHelperStillExists()
    {
        var helperId = await SeedHelperAsync("helper_dontdelete", "Do Not Delete", "true");

        await AsPersonaAsync(PersonaKind.UView);

        var deleteResponse = await client.DeleteAsync($"/api/helpers/{helperId}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_view lacks helpers.manage — DELETE /api/helpers/{id} must be 403");

        await AsPersonaAsync(PersonaKind.HelperAdmin);
        var getResponse = await client.GetAsync($"/api/helpers/{helperId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "the DELETE was 403 so the helper must still exist");
    }

    [Fact]
    public async Task UView_SetHelperValue_Returns403()
    {
        var helperId = await SeedHelperAsync("helper_value_test", "Value Test", "false");
        await AsPersonaAsync(PersonaKind.UView);

        var response = await client.PostAsJsonAsync($"/api/helpers/{helperId}/value",
            new SetHelperValueRequest("true"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_view has neither helpers.manage nor devices.control — POST /api/helpers/{id}/value must be 403");
    }

    [Fact]
    public async Task HelperAdmin_FullCrud_Succeeds()
    {
        await AsPersonaAsync(PersonaKind.HelperAdmin);

        var createReq = new CreateHelperRequest("Boolean", "helper_crud_flag", "CRUD Flag", "false", "{}", null);
        var createResponse = await client.PostAsJsonAsync("/api/helpers", createReq);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "helpers.manage user must be able to create helpers");
        var dto = await createResponse.Content.ReadFromJsonAsync<HelperDto>();
        dto!.Name.Should().Be("helper_crud_flag");

        var getResponse = await client.GetAsync($"/api/helpers/{dto.Id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "helpers.manage user must be able to get a helper by id");

        var listResponse = await client.GetAsync("/api/helpers");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "helpers.manage user must be able to list helpers");

        var updateResponse = await client.PutAsJsonAsync($"/api/helpers/{dto.Id}",
            new UpdateHelperRequest("Updated Display Name", "{}"));
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "helpers.manage user must be able to update helpers");

        var setValueResponse = await client.PostAsJsonAsync($"/api/helpers/{dto.Id}/value",
            new SetHelperValueRequest("true"));
        setValueResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "helpers.manage user must be able to set helper values");

        var deleteResponse = await client.DeleteAsync($"/api/helpers/{dto.Id}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "helpers.manage user must be able to delete helpers");
    }

    [Fact]
    public async Task A_dashboard_viewer_reads_helpers_but_cannot_change_or_manage_them()
    {
        var flagId = await SeedHelperAsync("helper_viewer_flag", "Viewer Flag", "false");
        var counterId = await SeedHelperAsync("helper_viewer_counter", "Viewer Counter", "0", "Counter", """{"min":0,"max":100}""");
        await AsPersonaAsync(PersonaKind.DashboardViewer);

        (await client.GetAsync("/api/helpers")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/helpers/{flagId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.PostAsJsonAsync($"/api/helpers/{flagId}/value", new SetHelperValueRequest("true")))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "changing a helper value needs devices.control");
        (await client.PostAsJsonAsync($"/api/helpers/{counterId}/increment", new IncrementHelperRequest(1L)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "incrementing a counter needs devices.control");
        (await client.PostAsJsonAsync("/api/helpers", new CreateHelperRequest("Boolean", "helper_viewer_new", "New", "false", "{}", null)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PutAsJsonAsync($"/api/helpers/{flagId}", new UpdateHelperRequest("Renamed", "{}")))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync($"/api/helpers/{flagId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/helpers/preview-expression", new PreviewHelperExpressionRequest("1 + 1")))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var flag = await client.GetFromJsonAsync<HelperDto>($"/api/helpers/{flagId}");
        flag!.ValueJson.Should().Be("false");
        flag.DisplayName.Should().Be("Viewer Flag");
    }

    [Fact]
    public async Task A_dashboard_user_with_device_control_changes_helper_values_but_cannot_manage_helpers()
    {
        var flagId = await SeedHelperAsync("helper_family_flag", "Family Flag", "false");
        var counterId = await SeedHelperAsync("helper_family_counter", "Family Counter", "0", "Counter", """{"min":0,"max":100}""");
        await AsPersonaAsync(PersonaKind.DashboardController);

        (await client.PostAsJsonAsync($"/api/helpers/{flagId}/value", new SetHelperValueRequest("true")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/api/helpers/{counterId}/increment", new IncrementHelperRequest(3L)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/helpers", new CreateHelperRequest("Boolean", "helper_family_new", "New", "false", "{}", null)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "creating a helper stays helpers.manage");
        (await client.PutAsJsonAsync($"/api/helpers/{flagId}", new UpdateHelperRequest("Renamed", "{}")))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "editing a helper stays helpers.manage");
        (await client.PostAsJsonAsync("/api/helpers/preview-expression", new PreviewHelperExpressionRequest("1 + 1")))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "the expression preview stays helpers.manage");
        (await client.DeleteAsync($"/api/helpers/{flagId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var flag = await client.GetFromJsonAsync<HelperDto>($"/api/helpers/{flagId}");
        flag!.ValueJson.Should().Be("true");
        flag.DisplayName.Should().Be("Family Flag");
    }

    [Fact]
    public async Task A_helper_on_a_device_hidden_from_the_user_is_neither_listed_read_nor_changed()
    {
        var hiddenDevice = await factory.CreateDeviceAsync($"authz-hidden-{Guid.NewGuid():N}", "Hidden Panel", null, controllable: true);
        var openDevice = await factory.CreateDeviceAsync($"authz-open-{Guid.NewGuid():N}", "Open Panel", null, controllable: true);
        var hiddenId = await SeedHelperAsync("helper_hidden_flag", "Hidden Flag", "false", attachedTo: hiddenDevice);
        var openId = await SeedHelperAsync("helper_open_flag", "Open Flag", "false", attachedTo: openDevice);
        var globalId = await SeedHelperAsync("helper_global_flag", "Global Flag", "false");
        var hiddenCounterId = await SeedHelperAsync("helper_hidden_counter", "Hidden Counter", "0", "Counter", """{"min":0,"max":100}""", attachedTo: hiddenDevice);
        var openCounterId = await SeedHelperAsync("helper_open_counter", "Open Counter", "0", "Counter", """{"min":0,"max":100}""", attachedTo: openDevice);
        await AsPersonaAsync(PersonaKind.DashboardController);
        await RestrictDeviceAsync(hiddenDevice, DeviceAccessOverrideMode.Hidden);

        var listed = await client.GetFromJsonAsync<List<HelperDto>>("/api/helpers");
        listed!.Select(h => h.Id).Should().Contain([openId, globalId, openCounterId]).And.NotContain([hiddenId, hiddenCounterId]);
        (await client.GetFromJsonAsync<List<HelperDto>>($"/api/helpers?deviceId={hiddenDevice}")).Should().BeEmpty();
        (await client.GetFromJsonAsync<List<HelperDto>>($"/api/helpers?deviceId={openDevice}"))!.Select(h => h.Id).Should().BeEquivalentTo([openId, openCounterId]);
        (await client.GetAsync($"/api/helpers/{hiddenId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync($"/api/helpers/{hiddenId}/value", new SetHelperValueRequest("true")))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync($"/api/helpers/{hiddenCounterId}/increment", new IncrementHelperRequest(1L)))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await client.PostAsJsonAsync($"/api/helpers/{openId}/value", new SetHelperValueRequest("true")))
            .StatusCode.Should().Be(HttpStatusCode.OK, "a helper on a device the user controls stays writable");
        (await client.PostAsJsonAsync($"/api/helpers/{globalId}/value", new SetHelperValueRequest("true")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/api/helpers/{openCounterId}/increment", new IncrementHelperRequest(1L)))
            .StatusCode.Should().Be(HttpStatusCode.OK, "a counter on a device the user controls stays incrementable");
        await AsSeedAdminAsync();
        (await client.GetFromJsonAsync<HelperDto>($"/api/helpers/{hiddenId}"))!.ValueJson.Should().Be("false");
        (await client.GetFromJsonAsync<HelperDto>($"/api/helpers/{hiddenCounterId}"))!.ValueJson.Should().Be("0");
    }

    [Fact]
    public async Task A_helper_on_a_view_only_device_is_read_but_its_value_is_not_changed()
    {
        var device = await factory.CreateDeviceAsync($"authz-viewonly-{Guid.NewGuid():N}", "View Only Panel", null, controllable: true);
        var flagId = await SeedHelperAsync("helper_viewonly_flag", "View Only Flag", "false", attachedTo: device);
        var counterId = await SeedHelperAsync("helper_viewonly_counter", "View Only Counter", "0", "Counter", """{"min":0,"max":100}""", attachedTo: device);
        await AsPersonaAsync(PersonaKind.DashboardController);
        await RestrictDeviceAsync(device, DeviceAccessOverrideMode.ViewOnly);

        (await client.GetAsync($"/api/helpers/{flagId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/api/helpers/{flagId}/value", new SetHelperValueRequest("true")))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync($"/api/helpers/{counterId}/increment", new IncrementHelperRequest(1L)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await client.GetFromJsonAsync<HelperDto>($"/api/helpers/{flagId}"))!.ValueJson.Should().Be("false");
        await AsSeedAdminAsync();
        (await client.PostAsJsonAsync($"/api/helpers/{flagId}/value", new SetHelperValueRequest("true")))
            .StatusCode.Should().Be(HttpStatusCode.OK, "helper management is not bound by another user's device restriction");
    }

    [Fact]
    public async Task A_user_without_dashboard_or_helper_rights_cannot_read_helpers()
    {
        var flagId = await SeedHelperAsync("helper_noperm_flag", "No Permission Flag", "false");
        await AsPersonaAsync(PersonaKind.NoPermissions);

        (await client.GetAsync("/api/helpers")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/helpers/{flagId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ScenesRunner_ActivateScene_Returns200_UnderSceneAccessControl()
    {
        var sceneId = await SeedSceneAsync("Scene Access Runner Activate Test");

        await AsPersonaAsync(PersonaKind.ScenesRunner);

        var response = await client.PostAsync($"/api/scenes/{sceneId}/activate", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "scenes.control is scene visibility and the user has not been revoked — activation is gated on the per-scene ACL, not scenes.manage");
    }

    [Fact]
    public async Task ScenesRunner_ListsScenes_ButCannotCreateEditOrDeleteThem()
    {
        var sceneId = await SeedSceneAsync("Scene Runner Cannot Edit");
        await AsPersonaAsync(PersonaKind.ScenesRunner);

        (await client.GetAsync("/api/scenes")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/scenes/{sceneId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var create = await client.PostAsJsonAsync(
            "/api/scenes",
            new CreateSceneRequest("Runner scene", null, null, null, IsEnabled: true, Array.Empty<CreateSceneDeviceActionRequest>()));
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden, "scenes.control may run a scene, not author one");
        (await client.DeleteAsync($"/api/scenes/{sceneId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UGuest_ActivateScene_Returns403_BecauseDeviceRightsAreNotSceneRights()
    {
        var sceneId = await SeedSceneAsync("Scene Access Guest Activate Test");

        await AsPersonaAsync(PersonaKind.UGuest);

        var response = await client.PostAsync($"/api/scenes/{sceneId}/activate", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "devices.view and devices.control do not open the scenes surface; scenes.control does");
    }

    [Fact]
    public async Task ScenesAdmin_ActivateScene_Returns200()
    {
        var sceneId = await SeedSceneAsync("Scenes Admin Activate");
        await AsPersonaAsync(PersonaKind.ScenesAdmin);

        var response = await client.PostAsync($"/api/scenes/{sceneId}/activate", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "scenes.manage user must be able to activate scenes without a 403");
    }

    [Fact]
    public async Task NoPermissions_ListScenes_Returns403()
    {
        await AsPersonaAsync(PersonaKind.NoPermissions);

        var response = await client.GetAsync("/api/scenes");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a user with no relevant permissions must not be able to list scenes");
    }

    [Fact]
    public async Task UView_ListScenes_Returns403_BecauseDevicesViewIsNotSceneVisibility()
    {
        await AsPersonaAsync(PersonaKind.UView);

        var response = await client.GetAsync("/api/scenes");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_view has devices.view only; scenes are opened by scenes.control or scenes.manage");
    }

    [Fact]
    public async Task UView_ListGeofences_Returns403()
    {
        await AsPersonaAsync(PersonaKind.UView);

        var response = await client.GetAsync("/api/geofences");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_view lacks geofences.manage — GET /api/geofences must be 403");
    }

    [Fact]
    public async Task UGuest_ListGeofences_Returns403()
    {
        await AsPersonaAsync(PersonaKind.UGuest);

        var response = await client.GetAsync("/api/geofences");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "u_guest lacks geofences.manage — GET /api/geofences must be 403");
    }

    [Fact]
    public async Task GeofencesAdmin_ListGeofences_Returns200()
    {
        await AsPersonaAsync(PersonaKind.GeofencesAdmin);

        var response = await client.GetAsync("/api/geofences");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "geofences.view gates this controller since the 2026-08-16 read/write split");
    }

    [Fact]
    public async Task GeofencesViewer_ListGeofences_Returns200()
    {
        await AsPersonaAsync(PersonaKind.GeofencesViewer);

        var response = await client.GetAsync("/api/geofences");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "reading the household's places is exactly what geofences.view is for");
    }

    [Fact]
    public async Task GeofencesViewer_CreateGeofence_Returns403()
    {
        await AsPersonaAsync(PersonaKind.GeofencesViewer);

        var response = await client.PostAsJsonAsync(
            "/api/geofences",
            new { name = "view-only", latitude = 52.23, longitude = 21.01, radiusMeters = 150 });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "geofences.view may read; changing a place requires geofences.manage");
    }

    [Fact]
    public async Task AutomationsUser_ListGeofences_Returns403_SinceTheSplit()
    {
        await AsPersonaAsync(PersonaKind.AutomationsUser);

        var response = await client.GetAsync("/api/geofences");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "automations.manage no longer carries the geofence editor — a geofence is a place, not a rule");
    }

    [Fact]
    public async Task Geofences_AreHouseholdWide_ForReadingAndForManaging()
    {
        await AsPersonaAsync(PersonaKind.GeofencesAdmin);
        var created = await client.PostAsJsonAsync(
            "/api/geofences",
            new CreateGeofenceRequest("Household school", 52.23, 21.01, 150));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var geofenceId = (await created.Content.ReadFromJsonAsync<GeofenceResponse>())!.Id;

        await AsPersonaAsync(PersonaKind.GeofencesViewer);
        var listed = await client.GetFromJsonAsync<IReadOnlyCollection<GeofenceResponse>>("/api/geofences");
        listed!.Select(g => g.Id).Should().Contain(geofenceId, "a read-only member sees the zones the admin drew");
        (await client.GetAsync($"/api/geofences/{geofenceId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        await AsPersonaAsync(PersonaKind.GeofencesAdmin);
        (await client.PutAsJsonAsync($"/api/geofences/{geofenceId}", new UpdateGeofenceRequest("Moved", 52.24, 21.02, 200)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent, "any manager edits any zone");
        (await client.DeleteAsync($"/api/geofences/{geofenceId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public Task Locations_OtherMembers_Open_ForLocationsView() => AssertOtherMembersLocationsOpenAsync(PersonaKind.LocationsViewer);

    [Fact]
    public Task Locations_OtherMembers_Open_ForHomeManage_WhichImpliesLocationsView() => AssertOtherMembersLocationsOpenAsync(PersonaKind.HomeManager);

    private async Task AssertOtherMembersLocationsOpenAsync(PersonaKind persona)
    {
        var otherUserId = await factory.CreateUserAsync($"loc-sharer-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        await AsPersonaAsync(persona);

        (await client.GetAsync("/api/locations/users/latest")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/locations/user/{otherUserId}/history")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/locations/user/{otherUserId}/latest")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Locations_OtherMembers_AreForbidden_WithoutLocationsViewOrHomeManage_ButOwnStayOpen()
    {
        var otherUserId = await factory.CreateUserAsync($"loc-sharer-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        await AsPersonaAsync(PersonaKind.GeofencesViewer);

        (await client.GetAsync("/api/locations/users/latest")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/locations/user/{otherUserId}/latest")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/locations/user/{otherUserId}/history")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/locations/me/devices/latest")).StatusCode.Should().Be(HttpStatusCode.OK,
            "a caller's own handsets need no permission");
    }

    private enum PersonaKind
    {
        UView,
        UGuest,
        HelperAdmin,
        ScenesAdmin,
        ScenesRunner,
        AutomationsUser,
        GeofencesViewer,
        GeofencesAdmin,
        LocationsViewer,
        HomeManager,
        DashboardViewer,
        DashboardController,
        NoPermissions,
    }

    private async Task AsPersonaAsync(PersonaKind persona)
    {
        var permissions = PersonaPermissions(persona);
        var userId = await SeedRoleAndUserAsync($"authz-{persona}-{Guid.NewGuid():N}", permissions);
        TestAuthHandler.UserId = userId;
        TestAuthHandler.UserName = $"authz-{persona}";
        TestAuthHandler.ExcludedPermissions.Clear();
        foreach (var code in PermissionCodes.All)
        {
            if (!permissions.Contains(code))
            {
                TestAuthHandler.ExcludedPermissions.Add(code);
            }
        }
    }

    private static HashSet<string> PersonaPermissions(PersonaKind persona) => persona switch
    {
        PersonaKind.UView => [PermissionCodes.DevicesView],
        PersonaKind.UGuest => [PermissionCodes.DevicesView, PermissionCodes.DevicesControl],
        PersonaKind.HelperAdmin => [PermissionCodes.HelpersManage],
        PersonaKind.ScenesAdmin => [PermissionCodes.ScenesManage],
        PersonaKind.ScenesRunner => [PermissionCodes.ScenesControl],
        PersonaKind.AutomationsUser => [PermissionCodes.AutomationsManage],
        PersonaKind.GeofencesViewer => [PermissionCodes.GeofencesView],
        PersonaKind.GeofencesAdmin => [PermissionCodes.GeofencesView, PermissionCodes.GeofencesManage],
        PersonaKind.LocationsViewer => [PermissionCodes.LocationsView],
        PersonaKind.HomeManager => [PermissionCodes.HomeManage],
        PersonaKind.DashboardViewer => [PermissionCodes.DashboardsView],
        PersonaKind.DashboardController => [PermissionCodes.DashboardsView, PermissionCodes.DevicesControl],
        PersonaKind.NoPermissions => [],
        _ => throw new InvalidOperationException($"Unknown persona '{persona}'"),
    };

    private async Task<Guid> SeedRoleAndUserAsync(string userName, HashSet<string> permissions)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var roleId = Guid.NewGuid();
        db.Roles.Add(new Role(roleId, $"Authz {userName}", $"test role for {userName}", isSystem: false));

        var permissionsByCode = await db.Permissions.AsNoTracking()
            .ToDictionaryAsync(p => p.Code, p => p.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var code in permissions)
        {
            if (!permissionsByCode.TryGetValue(code, out var permissionId))
                throw new InvalidOperationException($"Permission '{code}' not found in DB. Did the seeder run?");
            db.RolePermissions.Add(new RolePermission(roleId, permissionId));
        }

        var userId = Guid.NewGuid();
        db.Users.Add(new User(userId, userName, userName, $"{userName}@authz.test", UserStatus.Active, false));
        db.UserRoles.Add(new UserRole(userId, roleId, factory.Clock.UtcNow));
        await db.SaveChangesAsync();
        return userId;
    }

    private async Task RestrictDeviceAsync(Guid deviceId, DeviceAccessOverrideMode mode)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(TestAuthHandler.UserId, deviceId, mode, factory.Clock.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task AsSeedAdminAsync()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"authz-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserName = "authz-admin";
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    private async Task<Guid> SeedHelperAsync(string name, string displayName, string valueJson, string type = "Boolean", string configJson = "{}", Guid? attachedTo = null)
    {
        var savedUserId = TestAuthHandler.UserId;
        var savedExcluded = TestAuthHandler.ExcludedPermissions.ToHashSet();
        var savedUserName = TestAuthHandler.UserName;

        var adminUserId = await factory.CreateUserAsync(
            $"authz-seed-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminUserId;
        TestAuthHandler.UserName = "authz-seed-admin";
        TestAuthHandler.ExcludedPermissions.Clear();

        var req = new CreateHelperRequest(type, name, displayName, valueJson, configJson, attachedTo);
        var resp = await client.PostAsJsonAsync("/api/helpers", req);
        resp.EnsureSuccessStatusCode();
        var dto = await resp.Content.ReadFromJsonAsync<HelperDto>();

        TestAuthHandler.UserId = savedUserId;
        TestAuthHandler.UserName = savedUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        foreach (var code in savedExcluded) TestAuthHandler.ExcludedPermissions.Add(code);

        return dto!.Id;
    }

    private async Task<Guid> SeedSceneAsync(string name)
    {
        var savedUserId = TestAuthHandler.UserId;
        var savedExcluded = TestAuthHandler.ExcludedPermissions.ToHashSet();
        var savedUserName = TestAuthHandler.UserName;

        var adminUserId = await factory.CreateUserAsync(
            $"authz-scene-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminUserId;
        TestAuthHandler.UserName = "authz-scene-admin";
        TestAuthHandler.ExcludedPermissions.Clear();

        var req = new CreateSceneRequest(name, "test scene", null, null, true, []);
        var resp = await client.PostAsJsonAsync("/api/scenes", req);
        resp.EnsureSuccessStatusCode();
        var scene = await resp.Content.ReadFromJsonAsync<SceneResponse>();

        TestAuthHandler.UserId = savedUserId;
        TestAuthHandler.UserName = savedUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        foreach (var code in savedExcluded) TestAuthHandler.ExcludedPermissions.Add(code);

        return scene!.Id;
    }
}
