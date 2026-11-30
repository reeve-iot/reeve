using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ManagedHomeApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public ManagedHomeApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    private static void ManagedHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Managed:Home:Name", "Cabin");
        builder.UseSetting("Managed:Home:TimeZoneId", "America/New_York");
        builder.UseSetting("Managed:Home:Latitude", "40.7");
        builder.UseSetting("Managed:Home:Longitude", "-74");
        builder.UseSetting("Managed:Home:RadiusMeters", "250");
        builder.UseSetting("Managed:Home:Locale", "en-US");
        builder.UseSetting("Managed:Home:Currency", "USD");
    }

    private static async Task AssertFeatureManagedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("feature_managed");
        body.GetProperty("feature").GetString().Should().Be("home");
    }

    [Fact]
    public async Task A_managed_home_is_returned_as_declared_and_listed_among_the_managed_features()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("home-managed-get", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using var host = factory.WithWebHostBuilder(ManagedHost);
        using var client = host.CreateClient();

        var home = await client.GetFromJsonAsync<HomeResponse>("/api/home");
        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");

        (home!.Name, home.TimeZoneId, home.Latitude, home.Longitude, home.RadiusMeters, home.Locale, home.Currency)
            .Should().Be(("Cabin", "America/New_York", 40.7, -74d, 250d, "en-US", "USD"));
        me.GetProperty("features").GetProperty("managedFeatures").EnumerateArray().Select(e => e.GetString()).Should().Contain("home");
    }

    [Fact]
    public async Task A_managed_home_refuses_both_writes_with_409_feature_managed()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("home-managed-put", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using var host = factory.WithWebHostBuilder(ManagedHost);
        using var client = host.CreateClient();

        await AssertFeatureManagedAsync(await client.PutAsJsonAsync("/api/home/settings", new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100)));
        await AssertFeatureManagedAsync(await client.PutAsJsonAsync("/api/home/location", new UpdateHomeLocationRequest(52.2, 21.0, 100)));
    }

    [Fact]
    public async Task A_managed_home_answers_a_user_without_home_manage_with_403_not_409_on_both_writes()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("home-managed-guest", SeedIds.GuestRoleId);
        using var host = factory.WithWebHostBuilder(ManagedHost);
        using var client = host.CreateClient();

        var settings = await client.PutAsJsonAsync("/api/home/settings", new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100));
        var location = await client.PutAsJsonAsync("/api/home/location", new UpdateHomeLocationRequest(52.2, 21.0, 100));

        settings.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        location.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Onboarding_a_managed_home_completes_without_touching_the_declared_home()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("home-managed-onboard", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using var host = factory.WithWebHostBuilder(ManagedHost);
        using var client = host.CreateClient();

        var completed = await client.PostAsJsonAsync("/api/users/me/onboarding/complete",
            new CompleteOnboardingRequest("Typed", "Europe/Warsaw", "pl-PL", "PLN", "Kitchen", false));

        completed.EnsureSuccessStatusCode();
        var home = await client.GetFromJsonAsync<HomeResponse>("/api/home");
        (home!.Name, home.TimeZoneId, home.Locale, home.Currency).Should().Be(("Cabin", "America/New_York", "en-US", "USD"));
        (await client.GetFromJsonAsync<OnboardingStatusResponse>("/api/users/me/onboarding"))!.ShouldShow.Should().BeFalse();
    }
}
