using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PatScopeEnforcementTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient cookieClient;

    public PatScopeEnforcementTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        cookieClient = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> ArrangeAdminUserAsync()
    {
        var userId = await factory.CreateUserAsync($"pat-scope-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;
        return userId;
    }

    private async Task<string> MintScopedPatAsync(string[] permissionCodes)
    {
        var scopePayload = new PatScopePayload(
            Permissions: permissionCodes,
            Devices: new PatDeviceFilterPayload("all"));

        var createRequest = new CreatePersonalAccessTokenRequest(
            Name: $"pat-scope-test-{Guid.NewGuid():N}",
            ExpiresAtUtc: null,
            Scopes: scopePayload);

        var createResponse = await cookieClient.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "PAT creation must succeed to run the scope enforcement test.");

        var result = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        result.Should().NotBeNull();
        return result!.Token;
    }

    private async Task<string> MintFullScopePatAsync()
    {
        var createRequest = new CreatePersonalAccessTokenRequest(
            Name: $"pat-scope-full-{Guid.NewGuid():N}",
            ExpiresAtUtc: null,
            Scopes: null);

        var createResponse = await cookieClient.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var result = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        return result!.Token;
    }

    [Fact]
    public async Task DevicesViewScopedPat_Returns403_OnAdminUsers()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/admin/users");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "users.manage is not in the token scope — service-layer EnsurePermissionAsync must block it.");
    }

    [Fact]
    public async Task DevicesViewScopedPat_Returns403_OnAdminAudit()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/admin/audit");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "audit.view is not in the token scope — service-layer EnsurePermissionAsync must block it.");
    }

    [Fact]
    public async Task DevicesViewScopedPat_Returns403_OnRooms()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/rooms");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "rooms.view is not in the token scope — service-layer EnsurePermissionAsync must block it.");
    }

    [Fact]
    public async Task DevicesViewScopedPat_Returns200_OnDevices()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/devices");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "devices.view is in the token scope — the request must be allowed through.");
    }

    [Fact]
    public async Task DevicesViewControlScopedPat_Returns200_OnDevices()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView, PermissionCodes.DevicesControl]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/devices");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "devices.view is in scope [devices.view, devices.control].");
    }

    [Fact]
    public async Task DevicesViewControlScopedPat_Returns403_OnUsersManage()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView, PermissionCodes.DevicesControl]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/admin/users");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "users.manage is not in scope [devices.view, devices.control].");
    }

    [Fact]
    public async Task FullScopePat_Returns200_OnAdminUsers()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintFullScopePatAsync();

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/admin/users");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a full-scope PAT must behave identically to the owner's session (no over-restriction).");
    }

    [Fact]
    public async Task An_administrators_SESSION_still_reaches_admin_users()
    {
        await ArrangeAdminUserAsync();

        var sessionClient = factory.CreateClient();

        var response = await sessionClient.GetAsync("/api/admin/users");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "the ceiling applies to tokens only — an interactive session keeps the owner's permissions.");
    }

    [Fact]
    public async Task FullScopePat_Returns200_OnDevices()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintFullScopePatAsync();

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/devices");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a full-scope PAT must behave identically to the owner's session.");
    }

    [Fact]
    public async Task FullScopePat_Returns200_OnRooms()
    {
        await ArrangeAdminUserAsync();
        var rawToken = await MintFullScopePatAsync();

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync("/api/rooms");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a full-scope PAT must behave identically to the owner's session (rooms.view in full DB set).");
    }

    [Fact]
    public async Task SessionCookieAuth_Returns200_OnAdminUsers_NoRegression()
    {
        await ArrangeAdminUserAsync();
        var response = await cookieClient.GetAsync("/api/admin/users");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "session-cookie auth must continue to use the full DB permission set.");
    }

    [Fact]
    public async Task SessionCookieAuth_Returns200_OnRooms_NoRegression()
    {
        await ArrangeAdminUserAsync();
        var response = await cookieClient.GetAsync("/api/rooms");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "session-cookie auth must continue to work.");
    }

    [Fact]
    public async Task SessionCookieAuth_Returns200_OnDevices_NoRegression()
    {
        await ArrangeAdminUserAsync();
        var response = await cookieClient.GetAsync("/api/devices");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "session-cookie auth must not be affected by the PAT scope enforcement.");
    }

    [Fact]
    public async Task DevicesViewScopedPat_Returns403_OnRawPropertyWrite()
    {
        await ArrangeAdminUserAsync();
        var deviceId = await factory.CreateControllableDeviceAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.PostAsJsonAsync($"/api/devices/{deviceId}/raw-properties", BuildRawWrite());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "devices.control is not in the token scope — the service-layer access context must deny the actuation.");
    }

    [Fact]
    public async Task DevicesViewScopedPat_Returns403_OnCanonicalCommand()
    {
        await ArrangeAdminUserAsync();
        var deviceId = await factory.CreateControllableDeviceAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.PostAsJsonAsync($"/api/devices/{deviceId}/canonical-commands", BuildCanonicalCommand());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "devices.control is not in the token scope — the actuation must be denied on the canonical command path.");
    }

    [Fact]
    public async Task DevicesControlScopedPat_IsNotForbidden_OnCanonicalCommand()
    {
        await ArrangeAdminUserAsync();
        var deviceId = await factory.CreateControllableDeviceAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView, PermissionCodes.DevicesControl]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.PostAsJsonAsync($"/api/devices/{deviceId}/canonical-commands", BuildCanonicalCommand());

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "devices.control IS in scope — the request must pass the access gate (a later 400/422 is fine; it must simply not be a scope 403).");
    }

    [Fact]
    public async Task DevicesControlScopedPat_IsNotForbidden_OnRawPropertyWrite()
    {
        await ArrangeAdminUserAsync();
        var deviceId = await factory.CreateControllableDeviceAsync();
        var rawToken = await MintScopedPatAsync([PermissionCodes.DevicesView, PermissionCodes.DevicesControl]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.PostAsJsonAsync($"/api/devices/{deviceId}/raw-properties", BuildRawWrite());

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "devices.control IS in scope — the request must pass the access gate (a later 200/400/422 is fine; it must simply not be a scope 403).");
    }

    [Fact]
    public async Task SessionCookieAuth_IsNotForbidden_OnRawPropertyWrite_NoRegression()
    {
        await ArrangeAdminUserAsync();
        var deviceId = await factory.CreateControllableDeviceAsync();

        var response = await cookieClient.PostAsJsonAsync($"/api/devices/{deviceId}/raw-properties", BuildRawWrite());

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "cookie session retains its full devices.control permission — the command path must not be over-restricted.");
    }

    private static RawPropertyWriteRequest BuildRawWrite() =>
        new(new Dictionary<string, JsonElement>
        {
            ["state"] = JsonSerializer.SerializeToElement(true),
        });

    private static Reeve.Contracts.Devices.Canonical.CanonicalDeviceCommandRequest BuildCanonicalCommand() =>
        new(Reeve.Contracts.Devices.Canonical.DeviceType.Light,
            new[] { Reeve.Contracts.Devices.Canonical.DeviceCommandValue.Toggle("light.isOn", true) });

    private async Task<string> MintDeviceScopedPatAsync(string[] permissionCodes, Guid[] deviceIds)
    {
        var scopePayload = new PatScopePayload(
            Permissions: permissionCodes,
            Devices: new PatDeviceFilterPayload("devices", GroupIds: null, DeviceIds: deviceIds));

        var createRequest = new CreatePersonalAccessTokenRequest(
            Name: $"pat-scope-devscope-{Guid.NewGuid():N}",
            ExpiresAtUtc: null,
            Scopes: scopePayload);

        var createResponse = await cookieClient.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "device-scoped PAT creation must succeed to run the device-filter test.");
        var result = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        return result!.Token;
    }

    [Fact]
    public async Task DeviceScopedPat_Returns403_OnCommand_ForOutOfScopeDevice()
    {
        await ArrangeAdminUserAsync();
        var deviceA = await factory.CreateDeviceAsync("0xPATSCOPED0A", "Scoped A", null, controllable: true);
        var deviceB = await factory.CreateDeviceAsync("0xPATSCOPED0B", "Scoped B", null, controllable: true);
        var rawToken = await MintDeviceScopedPatAsync([PermissionCodes.DevicesView, PermissionCodes.DevicesControl], [deviceA]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var outOfScope = await patClient.PostAsJsonAsync($"/api/devices/{deviceB}/raw-properties", BuildRawWrite());
        outOfScope.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "device B is outside the token's device-filter scope — the service-layer PAT device-scope check must deny it.");

        var inScope = await patClient.PostAsJsonAsync($"/api/devices/{deviceA}/raw-properties", BuildRawWrite());
        inScope.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "device A IS in the token's device-filter scope — the request must pass the access gate.");
    }

    [Fact]
    public async Task DeviceScopedPat_Returns404_OnRead_ForOutOfScopeDevice()
    {
        await ArrangeAdminUserAsync();
        var deviceA = await factory.CreateDeviceAsync("0xPATSCOPEDRA", "Scoped Read A", null, controllable: false);
        var deviceB = await factory.CreateDeviceAsync("0xPATSCOPEDRB", "Scoped Read B", null, controllable: false);
        var rawToken = await MintDeviceScopedPatAsync([PermissionCodes.DevicesView], [deviceA]);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var outOfScope = await patClient.GetAsync($"/api/devices/{deviceB}");
        outOfScope.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "device B is outside the token's device-filter scope — its detail must not be readable, nor its existence told.");

        var inScope = await patClient.GetAsync($"/api/devices/{deviceA}");
        inScope.StatusCode.Should().Be(HttpStatusCode.OK,
            "device A IS in scope — its detail must be readable.");
    }
}
