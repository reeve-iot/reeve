using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DeviceAreaLabelsApiTests
{
    private static readonly SetDeviceAreaLabelRequest Clear = new("Area 11001", null);

    private readonly ReeveApiFactory factory;
    private readonly HttpClient cookieClient;

    public DeviceAreaLabelsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        cookieClient = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<HttpClient> DeviceScopedPatClientAsync(Guid allowedDevice)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"area-labels-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var request = new CreatePersonalAccessTokenRequest(
            $"area-labels-{Guid.NewGuid():N}",
            null,
            Scopes: new PatScopePayload(
                [PermissionCodes.DevicesView, PermissionCodes.DevicesManage],
                new PatDeviceFilterPayload("devices", DeviceIds: [allowedDevice])));
        var created = await cookieClient.PostAsJsonAsync("/api/users/me/tokens", request);
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {(await created.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>())!.Token}");
        return client;
    }

    [Fact]
    public async Task An_anonymous_caller_is_refused_on_read_and_write()
    {
        var device = await factory.CreateDeviceAsync("0xAREAANON1", "Vacuum", null, controllable: true);
        var previousUser = TestAuthHandler.UserId;
        TestAuthHandler.UserId = Guid.Empty;
        try
        {
            var read = await cookieClient.GetAsync($"/api/devices/{device}/area-labels");
            var write = await cookieClient.PutAsJsonAsync($"/api/devices/{device}/area-labels", Clear);

            read.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            write.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        finally
        {
            TestAuthHandler.UserId = previousUser;
        }
    }

    [Fact]
    public async Task A_token_scoped_away_from_the_device_is_answered_not_found_on_read_and_write()
    {
        var inScope = await factory.CreateDeviceAsync("0xAREASCOPE1", "Vacuum A", null, controllable: true);
        var outOfScope = await factory.CreateDeviceAsync("0xAREASCOPE2", "Vacuum B", null, controllable: true);
        var patClient = await DeviceScopedPatClientAsync(inScope);

        var read = await patClient.GetAsync($"/api/devices/{outOfScope}/area-labels");
        var write = await patClient.PutAsJsonAsync($"/api/devices/{outOfScope}/area-labels", Clear);

        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        write.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await patClient.GetAsync($"/api/devices/{inScope}/area-labels")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await patClient.PutAsJsonAsync($"/api/devices/{inScope}/area-labels", Clear)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
