using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class LocationsReporterScopingApiTests : IDisposable
{
    private const string UnlabelledOnTheWire = "__unlabelled__";
    private const double UnlabelledLatitude = 54.1;
    private const double LabelledLatitude = 54.9;

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public LocationsReporterScopingApiTests(ReeveApiFactory factory)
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

    private async Task SeedTwoReportersAsync()
    {
        var older = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            UnlabelledLatitude, 18.6, null, null, null, null,
            factory.Clock.UtcNow.AddMinutes(-5), DeviceKind.Phone, null));
        older.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var newer = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            LabelledLatitude, 18.6, null, null, null, null,
            factory.Clock.UtcNow.AddMinutes(-1), DeviceKind.Phone, "install-a", "Pixel 8"));
        newer.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private async Task<UserLocationResponse?> GetLatestAsync(string query)
    {
        var response = await client.GetAsync($"/api/locations/me/latest{query}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<UserLocationResponse>();
    }

    [Fact]
    public async Task The_reserved_label_scopes_me_latest_to_the_unlabelled_reporter()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("scope-me-latest", SeedIds.HouseholdMemberRoleId);
        await SeedTwoReportersAsync();

        var scoped = await GetLatestAsync($"?deviceKind=Phone&reporterLabel={UnlabelledOnTheWire}");

        scoped.Should().NotBeNull();
        scoped!.Latitude.Should().Be(UnlabelledLatitude, "the unlabelled device reports its OWN position");
        scoped.ReporterLabel.Should().BeNull();
    }

    [Fact]
    public async Task An_empty_reporter_label_does_not_scope_me_latest()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("scope-me-empty", SeedIds.HouseholdMemberRoleId);
        await SeedTwoReportersAsync();

        var unscoped = await GetLatestAsync("?deviceKind=Phone&reporterLabel=");

        unscoped.Should().NotBeNull();
        unscoped!.Latitude.Should().Be(LabelledLatitude);
        unscoped.ReporterLabel.Should().Be("install-a");
    }

    [Fact]
    public async Task An_absent_reporter_label_still_means_any_reporter()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("scope-me-absent", SeedIds.HouseholdMemberRoleId);
        await SeedTwoReportersAsync();

        var unscoped = await GetLatestAsync("?deviceKind=Phone");

        unscoped!.Latitude.Should().Be(LabelledLatitude);
    }

    [Fact]
    public async Task A_real_installation_label_still_scopes_to_its_own_handset()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("scope-me-labelled", SeedIds.HouseholdMemberRoleId);
        await SeedTwoReportersAsync();

        var scoped = await GetLatestAsync("?deviceKind=Phone&reporterLabel=install-a");

        scoped!.Latitude.Should().Be(LabelledLatitude);
        scoped.ReporterLabel.Should().Be("install-a");
    }

    [Fact]
    public async Task The_reserved_label_scopes_me_history_to_the_unlabelled_reporter()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("scope-me-history", SeedIds.HouseholdMemberRoleId);
        await SeedTwoReportersAsync();

        var response = await client.GetAsync($"/api/locations/me/history?deviceKind=Phone&reporterLabel={UnlabelledOnTheWire}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>();
        rows.Should().ContainSingle().Which.ReporterLabel.Should().BeNull();
    }

    [Fact]
    public async Task An_empty_reporter_label_does_not_scope_me_history()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("scope-history-empty", SeedIds.HouseholdMemberRoleId);
        await SeedTwoReportersAsync();

        var response = await client.GetAsync("/api/locations/me/history?deviceKind=Phone&reporterLabel=");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>();
        rows.Should().HaveCount(2, "an empty query value binds to null, which means any reporter");
    }

    [Fact]
    public async Task The_reserved_label_scopes_the_admin_user_routes_to_the_unlabelled_reporter()
    {
        var adminUserId = await factory.CreateUserAsync("scope-admin", SeedIds.AdministratorRoleId);
        var targetUserId = await factory.CreateUserAsync("scope-target", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = targetUserId;
        await SeedTwoReportersAsync();
        TestAuthHandler.UserId = adminUserId;

        var latest = await client.GetAsync(
            $"/api/locations/user/{targetUserId}/latest?deviceKind=Phone&reporterLabel={UnlabelledOnTheWire}");
        latest.StatusCode.Should().Be(HttpStatusCode.OK);
        var fix = await latest.Content.ReadFromJsonAsync<UserLocationResponse>();
        fix!.Latitude.Should().Be(UnlabelledLatitude);

        var history = await client.GetAsync(
            $"/api/locations/user/{targetUserId}/history?deviceKind=Phone&reporterLabel={UnlabelledOnTheWire}");
        history.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = await history.Content.ReadFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>();
        rows.Should().ContainSingle().Which.ReporterLabel.Should().BeNull();
    }

    [Fact]
    public async Task The_reserved_label_scopes_the_household_roster_to_unlabelled_reporters()
    {
        var adminUserId = await factory.CreateUserAsync("scope-roster-admin", SeedIds.AdministratorRoleId);
        var targetUserId = await factory.CreateUserAsync("scope-roster-target", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = targetUserId;
        await SeedTwoReportersAsync();
        TestAuthHandler.UserId = adminUserId;

        var response = await client.GetAsync(
            $"/api/locations/users/latest?deviceKind=Phone&reporterLabel={UnlabelledOnTheWire}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>();
        rows.Should().ContainSingle().Which.Latitude.Should().Be(UnlabelledLatitude);
    }

    [Fact]
    public async Task A_reported_label_matching_the_reserved_value_is_stored_as_unlabelled()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("scope-reserved-write", SeedIds.HouseholdMemberRoleId);

        var post = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
            UnlabelledLatitude, 18.6, null, null, null, null,
            factory.Clock.UtcNow, DeviceKind.Phone, UnlabelledOnTheWire));
        post.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var scoped = await GetLatestAsync($"?deviceKind=Phone&reporterLabel={UnlabelledOnTheWire}");

        scoped!.ReporterLabel.Should().BeNull();
        scoped.Latitude.Should().Be(UnlabelledLatitude);
    }
}
