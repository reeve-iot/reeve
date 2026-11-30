using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class LocationsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public LocationsApiTests(ReeveApiFactory factory)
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
    public async Task GetUserHistory_returns_locations_for_authorized_user()
    {
        var adminUserId = await factory.CreateUserAsync("loc-admin", SeedIds.AdministratorRoleId);
        var targetUserId = await factory.CreateUserAsync("loc-target", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = targetUserId;

        var post1 = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            52.2297, 21.0122, null, null, null, null,
            factory.Clock.UtcNow.AddHours(-2), DeviceKind.Phone, null));
        post1.EnsureSuccessStatusCode();

        var post2 = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            52.2300, 21.0130, null, null, null, null,
            factory.Clock.UtcNow.AddHours(-1), DeviceKind.Phone, null));
        post2.EnsureSuccessStatusCode();

        TestAuthHandler.UserId = adminUserId;

        var response = await client.GetAsync($"/api/locations/user/{targetUserId}/history?limit=100");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>();
        result.Should().NotBeNull();
        result!.Count.Should().Be(2);
    }

    [Fact]
    public async Task GetUserHistory_returns_empty_when_no_locations()
    {
        var adminUserId = await factory.CreateUserAsync("loc-admin-empty", SeedIds.AdministratorRoleId);
        var targetUserId = await factory.CreateUserAsync("loc-target-empty", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminUserId;

        var response = await client.GetAsync($"/api/locations/user/{targetUserId}/history?limit=100");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>();
        result.Should().NotBeNull();
        result!.Should().BeEmpty();
    }

    [Fact]
    public async Task GetUserHistory_filters_by_from_date()
    {
        var adminUserId = await factory.CreateUserAsync("loc-admin-filter", SeedIds.AdministratorRoleId);
        var targetUserId = await factory.CreateUserAsync("loc-target-filter", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = targetUserId;

        var post1 = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            52.2297, 21.0122, null, null, null, null,
            factory.Clock.UtcNow.AddHours(-48), DeviceKind.Phone, null));
        post1.EnsureSuccessStatusCode();

        var post2 = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            52.2300, 21.0130, null, null, null, null,
            factory.Clock.UtcNow.AddHours(-1), DeviceKind.Phone, null));
        post2.EnsureSuccessStatusCode();

        TestAuthHandler.UserId = adminUserId;

        var from = factory.Clock.UtcNow.AddHours(-24).ToString("O");
        var response = await client.GetAsync($"/api/locations/user/{targetUserId}/history?from={Uri.EscapeDataString(from)}&limit=100");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>();
        result.Should().NotBeNull();
        result!.Count.Should().Be(1);
        result!.Single().Latitude.Should().BeApproximately(52.2300, 0.0001);
    }

    [Fact]
    public async Task GetLatestUserLocations_returns_latest_per_user_and_omits_users_without_location()
    {
        var adminUserId = await factory.CreateUserAsync("loc-bulk-admin", SeedIds.AdministratorRoleId);
        var userWithLocations = await factory.CreateUserAsync("loc-bulk-a", SeedIds.HouseholdMemberRoleId);
        var userWithoutLocation = await factory.CreateUserAsync("loc-bulk-b", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = userWithLocations;

        var older = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            52.2297, 21.0122, null, null, null, null,
            factory.Clock.UtcNow.AddHours(-2), DeviceKind.Phone, null));
        older.EnsureSuccessStatusCode();

        var newer = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            52.2300, 21.0130, null, null, null, null,
            factory.Clock.UtcNow.AddHours(-1), DeviceKind.Phone, null));
        newer.EnsureSuccessStatusCode();

        TestAuthHandler.UserId = adminUserId;

        var response = await client.GetAsync("/api/locations/users/latest");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>();
        result.Should().NotBeNull();
        result!.Should().ContainSingle(l => l.UserId == userWithLocations);
        result!.Should().NotContain(l => l.UserId == userWithoutLocation);
        var latest = result!.Single(l => l.UserId == userWithLocations);
        latest.Latitude.Should().BeApproximately(52.2300, 0.0001);
    }

    [Fact]
    public async Task GetLatestUserLocations_requires_locations_view_or_home_manage()
    {
        var memberUserId = await factory.CreateUserAsync("loc-bulk-unauth", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = memberUserId;
        TestAuthHandler.ExcludedPermissions.Add("home.manage");
        TestAuthHandler.ExcludedPermissions.Add("locations.view");
        try
        {
            var response = await client.GetAsync("/api/locations/users/latest");
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove("home.manage");
            TestAuthHandler.ExcludedPermissions.Remove("locations.view");
        }
    }

    private static StringContent RawJson(string json) => new(json, Encoding.UTF8, "application/json");

    [Theory]
    [InlineData("{\"latitude\":52.2297,\"longitude\":21.0122,\"accuracy\":1e400}")]
    [InlineData("{\"latitude\":52.2297,\"longitude\":21.0122,\"speed\":-1e400}")]
    [InlineData("{\"latitude\":52.2297,\"longitude\":21.0122,\"heading\":1e400}")]
    [InlineData("{\"latitude\":1e400,\"longitude\":21.0122}")]
    [InlineData("{\"latitude\":52.2297,\"longitude\":21.0122,\"accuracy\":-5}")]
    [InlineData("{\"latitude\":52.2297,\"longitude\":21.0122,\"heading\":400}")]
    [InlineData("{\"latitude\":52.2297,\"longitude\":21.0122,\"altitude\":-99999}")]
    public async Task UpdateMyLocation_rejects_non_finite_or_out_of_range_telemetry(string body)
    {
        var userId = await factory.CreateUserAsync("loc-poison", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsync("/api/locations/me", RawJson(body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdateMyLocation_accepts_valid_finite_telemetry()
    {
        var userId = await factory.CreateUserAsync("loc-valid", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsync(
            "/api/locations/me",
            RawJson("{\"latitude\":52.2297,\"longitude\":21.0122,\"altitude\":120,\"accuracy\":5,\"speed\":10,\"heading\":180}"));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Theory]
    [InlineData("{\"longitude\":21.0122}")]
    [InlineData("{\"latitude\":52.2297}")]
    [InlineData("{}")]
    public async Task UpdateMyLocation_rejects_a_missing_coordinate(string body)
    {
        var userId = await factory.CreateUserAsync("loc-missing", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsync("/api/locations/me", RawJson(body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdateMyLocation_clamps_an_implausible_future_timestamp()
    {
        var userId = await factory.CreateUserAsync("loc-future", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var post = await client.PostAsync(
            "/api/locations/me",
            RawJson("{\"latitude\":52.2297,\"longitude\":21.0122,\"recordedAtUtc\":\"2999-01-01T00:00:00Z\"}"));
        post.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var response = await client.GetAsync("/api/locations/me/latest");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<UserLocationResponse>();
        result.Should().NotBeNull();
        result!.RecordedAtUtc.Year.Should().NotBe(2999, "a far-future client timestamp must be clamped");
        result!.RecordedAtUtc.Should().BeCloseTo(factory.Clock.UtcNow, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task GetUserHistory_requires_locations_view_or_home_manage()
    {
        var memberUserId = await factory.CreateUserAsync("loc-unauth", SeedIds.HouseholdMemberRoleId);
        var targetUserId = await factory.CreateUserAsync("loc-target-unauth", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = memberUserId;
        TestAuthHandler.ExcludedPermissions.Add("home.manage");
        TestAuthHandler.ExcludedPermissions.Add("locations.view");
        try
        {
            var response = await client.GetAsync($"/api/locations/user/{targetUserId}/history?limit=100");
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove("home.manage");
            TestAuthHandler.ExcludedPermissions.Remove("locations.view");
        }
    }
}
