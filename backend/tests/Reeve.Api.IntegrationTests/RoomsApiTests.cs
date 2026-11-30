using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class RoomsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public RoomsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task GetRooms_returns_empty_list_when_no_rooms_exist()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/rooms");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rooms = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<RoomResponse>>();
        rooms.Should().NotBeNull();
        rooms.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateRoom_returns_created_room()
    {
        var adminId = await factory.CreateUserAsync("rooms-admin-create", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new CreateRoomRequest("Living Room", 1, null);
        var response = await client.PostAsJsonAsync("/api/rooms", request);

        response.EnsureSuccessStatusCode();
        var room = await response.Content.ReadFromJsonAsync<RoomResponse>();
        room.Should().NotBeNull();
        room!.Name.Should().Be("Living Room");
        room.SortOrder.Should().Be(1);
    }

    [Fact]
    public async Task GetRooms_returns_created_room_in_list()
    {
        var adminId = await factory.CreateUserAsync("rooms-admin-list", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        await client.PostAsJsonAsync("/api/rooms", new CreateRoomRequest("Kitchen", 2, null));

        var response = await client.GetAsync("/api/rooms");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rooms = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<RoomResponse>>();
        rooms.Should().NotBeNull();
        rooms.Should().ContainSingle(r => r.Name == "Kitchen");
    }

    [Fact]
    public async Task UpdateRoom_returns_updated_room()
    {
        var adminId = await factory.CreateUserAsync("rooms-admin-update", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createResponse = await client.PostAsJsonAsync("/api/rooms", new CreateRoomRequest("Old Name", 1, null));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<RoomResponse>();

        var updateRequest = new UpdateRoomRequest("New Name", 5, "bed");
        var response = await client.PutAsJsonAsync($"/api/rooms/{created!.Id}", updateRequest);

        response.EnsureSuccessStatusCode();
        var updated = await response.Content.ReadFromJsonAsync<RoomResponse>();
        updated.Should().NotBeNull();
        updated!.Name.Should().Be("New Name");
        updated.SortOrder.Should().Be(5);
        updated.Icon.Should().Be("bed");
    }

    [Fact]
    public async Task UpdateRoom_returns_not_found_for_unknown_id()
    {
        var adminId = await factory.CreateUserAsync("rooms-admin-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/rooms/{Guid.NewGuid()}", new UpdateRoomRequest("Name", 1, null));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CreateRoom_with_icon_persists_icon()
    {
        var adminId = await factory.CreateUserAsync("rooms-admin-icon", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new CreateRoomRequest("Bedroom", 3, "bed");
        var response = await client.PostAsJsonAsync("/api/rooms", request);

        response.EnsureSuccessStatusCode();
        var room = await response.Content.ReadFromJsonAsync<RoomResponse>();
        room.Should().NotBeNull();
        room!.Icon.Should().Be("bed");
    }

    [Fact]
    public async Task GetRooms_accessible_by_household_member()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/rooms");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
