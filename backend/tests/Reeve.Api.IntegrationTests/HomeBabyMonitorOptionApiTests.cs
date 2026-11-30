using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class HomeBabyMonitorOptionApiTests : IDisposable
{
    private static readonly UpdateHomeSettingsRequest Settings = new("Europe/Warsaw", 52.2, 21.0, 100);
    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public HomeBabyMonitorOptionApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task With_the_option_on_home_and_the_current_user_report_it_and_a_matching_or_omitted_value_saves()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("home-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using var client = factory.CreateClient();

        (await client.GetFromJsonAsync<HomeResponse>("/api/home"))!.BabyMonitorEnabled.Should().BeTrue();
        (await client.GetFromJsonAsync<CurrentUserResponse>("/api/auth/me"))!.Features!.BabyMonitor.Should().BeTrue();

        var echoed = await client.PutAsJsonAsync("/api/home/settings",
            new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100) { BabyMonitorEnabled = true });
        echoed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await echoed.Content.ReadFromJsonAsync<HomeResponse>())!.BabyMonitorEnabled.Should().BeTrue();

        var omitted = await client.PutAsJsonAsync("/api/home/settings", Settings);
        omitted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await omitted.Content.ReadFromJsonAsync<HomeResponse>())!.BabyMonitorEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_value_that_differs_from_the_option_is_refused_and_changes_nothing()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("home-admin-off", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using var client = factory.CreateClient();

        var refused = await client.PutAsJsonAsync("/api/home/settings",
            new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100) { BabyMonitorEnabled = false });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetFromJsonAsync<HomeResponse>("/api/home"))!.TimeZoneId.Should().NotBe("Europe/Warsaw");
        (await client.GetFromJsonAsync<CurrentUserResponse>("/api/auth/me"))!.Features!.BabyMonitor.Should().BeTrue();
    }

    [Fact]
    public async Task With_the_option_off_home_and_the_current_user_report_it_off_and_a_true_value_is_refused()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("home-admin-flagoff", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("BabyMonitor:Enabled", "false"));
        using var client = host.CreateClient();

        (await client.GetFromJsonAsync<HomeResponse>("/api/home"))!.BabyMonitorEnabled.Should().BeFalse();
        (await client.GetFromJsonAsync<CurrentUserResponse>("/api/auth/me"))!.Features!.BabyMonitor.Should().BeFalse();
        var refused = await client.PutAsJsonAsync("/api/home/settings",
            new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100) { BabyMonitorEnabled = true });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
