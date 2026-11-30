using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class SceneInputValidationApiTests : IDisposable
{
    private const char NulByte = (char)0x0000;
    private const char RtlOverride = (char)0x202E;

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public SceneInputValidationApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
    }

    [Fact(DisplayName = "scene name longer than 200 chars returns 400 (not 500)")]
    public async Task CreateScene_nameTooLong_returns_400()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new CreateSceneRequest(new string('S', 201), null, null, null, true, []);

        var response = await client.PostAsJsonAsync("/api/scenes", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "scene description longer than 1000 chars returns 400 (not 500)")]
    public async Task CreateScene_descriptionTooLong_returns_400()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new CreateSceneRequest("Valid Name", new string('D', 1001), null, null, true, []);

        var response = await client.PostAsJsonAsync("/api/scenes", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "scene icon longer than 64 chars returns 400 (not 500)")]
    public async Task CreateScene_iconTooLong_returns_400()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new CreateSceneRequest("Valid Name 2", null, new string('I', 65), null, true, []);

        var response = await client.PostAsJsonAsync("/api/scenes", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "scene name with NUL byte returns 400 (not 500)")]
    public async Task CreateScene_nameWithNulByte_returns_400()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new CreateSceneRequest("bad" + NulByte + "name", null, null, null, true, []);

        var response = await client.PostAsJsonAsync("/api/scenes", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "scene description allows normal line breaks/tabs (still 201)")]
    public async Task CreateScene_descriptionWithLineBreaks_returns_201()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new CreateSceneRequest("Multiline Scene", "line one\nline two\tindented", null, null, true, []);

        var response = await client.PostAsJsonAsync("/api/scenes", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact(DisplayName = "room name with NUL byte returns 400 (not 500)")]
    public async Task CreateRoom_nameWithNulByte_returns_400()
    {
        var adminId = await factory.CreateUserAsync("scene-room-nul", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var request = new CreateRoomRequest("room" + NulByte + "name", 0, null);

        var response = await client.PostAsJsonAsync("/api/rooms", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "room name with RTL-override char returns 400")]
    public async Task CreateRoom_nameWithRtlOverride_returns_400()
    {
        var adminId = await factory.CreateUserAsync("scene-room-rtl", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var request = new CreateRoomRequest("pay" + RtlOverride + "elif.exe", 0, null);

        var response = await client.PostAsJsonAsync("/api/rooms", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "valid room name still creates (201)")]
    public async Task CreateRoom_validName_returns_201()
    {
        var adminId = await factory.CreateUserAsync("scene-room-ok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var request = new CreateRoomRequest("Living Room", 0, null);

        var response = await client.PostAsJsonAsync("/api/rooms", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }
}
