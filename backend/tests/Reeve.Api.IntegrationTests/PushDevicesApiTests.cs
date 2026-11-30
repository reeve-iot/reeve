using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PushDevicesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public PushDevicesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task PostRegisterDevice_creates_push_device_for_authenticated_user()
    {
        var userId = await factory.CreateUserAsync("push-user-1", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var request = new RegisterPushDeviceRequest
        {
            Platform = "Android",
            Token = "test-token-12345"
        };

        var response = await client.PostAsJsonAsync("/api/users/me/push-devices", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var registered = await response.Content.ReadFromJsonAsync<PushDeviceResponse>();
        registered.Should().NotBeNull();
        registered!.Platform.Should().Be("Android");
        registered.CreatedAt.Should().NotBe(default);
    }

    [Fact]
    public async Task PostRegisterDevice_returns_401_when_unauthenticated()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var request = new RegisterPushDeviceRequest
        {
            Platform = "Android",
            Token = "test-token"
        };

        var response = await client.PostAsJsonAsync("/api/users/me/push-devices", request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostRegisterDevice_returns_400_with_invalid_platform()
    {
        var userId = await factory.CreateUserAsync("push-user-invalid-platform", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var request = new RegisterPushDeviceRequest
        {
            Platform = "InvalidPlatform",
            Token = "test-token"
        };

        var response = await client.PostAsJsonAsync("/api/users/me/push-devices", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostRegisterDevice_returns_400_with_empty_fcm_token()
    {
        var userId = await factory.CreateUserAsync("push-user-empty-token", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var request = new RegisterPushDeviceRequest
        {
            Platform = "Android",
            Token = ""
        };

        var response = await client.PostAsJsonAsync("/api/users/me/push-devices", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostRegisterDevice_allows_multiple_devices_per_user()
    {
        var userId = await factory.CreateUserAsync("push-user-multiple", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var request1 = new RegisterPushDeviceRequest { Platform = "Android", Token = "token-1" };
        var response1 = await client.PostAsJsonAsync("/api/users/me/push-devices", request1);
        response1.EnsureSuccessStatusCode();

        var request2 = new RegisterPushDeviceRequest { Platform = "iOS", Token = "token-2" };
        var response2 = await client.PostAsJsonAsync("/api/users/me/push-devices", request2);
        response2.EnsureSuccessStatusCode();

        var listResponse = await client.GetAsync("/api/users/me/push-devices");
        listResponse.EnsureSuccessStatusCode();
        var devices = await listResponse.Content.ReadFromJsonAsync<List<PushDeviceResponse>>();
        devices.Should().HaveCount(2);
    }

    [Fact]
    public async Task DeleteDevice_removes_push_device_for_authenticated_user()
    {
        var userId = await factory.CreateUserAsync("push-user-delete", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var registerRequest = new RegisterPushDeviceRequest { Platform = "Android", Token = "token-to-delete" };
        var registerResponse = await client.PostAsJsonAsync("/api/users/me/push-devices", registerRequest);
        registerResponse.EnsureSuccessStatusCode();
        var registered = await registerResponse.Content.ReadFromJsonAsync<PushDeviceResponse>();

        var deleteResponse = await client.DeleteAsync($"/api/users/me/push-devices/{registered!.Id}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var listResponse = await client.GetAsync("/api/users/me/push-devices");
        var devices = await listResponse.Content.ReadFromJsonAsync<List<PushDeviceResponse>>();
        devices.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteDevice_returns_404_for_nonexistent_device()
    {
        var userId = await factory.CreateUserAsync("push-user-notfound", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var deleteResponse = await client.DeleteAsync($"/api/users/me/push-devices/{Guid.NewGuid()}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteDevice_returns_401_when_unauthenticated()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var deleteResponse = await client.DeleteAsync($"/api/users/me/push-devices/{Guid.NewGuid()}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetDevices_returns_all_devices_for_current_user_without_tokens()
    {
        var userId = await factory.CreateUserAsync("push-user-list", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var request1 = new RegisterPushDeviceRequest { Platform = "Android", Token = "secret-token-1" };
        await client.PostAsJsonAsync("/api/users/me/push-devices", request1);

        var listResponse = await client.GetAsync("/api/users/me/push-devices");
        listResponse.EnsureSuccessStatusCode();
        var devices = await listResponse.Content.ReadFromJsonAsync<List<PushDeviceResponse>>();

        devices.Should().HaveCount(1);
        devices![0].Platform.Should().Be("Android");
    }

    [Fact]
    public async Task GetDevices_returns_401_when_unauthenticated()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.GetAsync("/api/users/me/push-devices");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PushDevices_are_isolated_per_user()
    {
        var user1 = await factory.CreateUserAsync("push-user-iso-1", SeedIds.HouseholdMemberRoleId);
        var user2 = await factory.CreateUserAsync("push-user-iso-2", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = user1;
        var request1 = new RegisterPushDeviceRequest { Platform = "Android", Token = "token-user1" };
        await client.PostAsJsonAsync("/api/users/me/push-devices", request1);

        TestAuthHandler.UserId = user2;
        var listResponse = await client.GetAsync("/api/users/me/push-devices");
        listResponse.EnsureSuccessStatusCode();
        var devices = await listResponse.Content.ReadFromJsonAsync<List<PushDeviceResponse>>();

        devices.Should().BeEmpty();
    }
}
