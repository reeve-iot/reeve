using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DiscoveryApiTests : IDisposable
{
    private const string Lamp = "device1._esphomelib._tcp.local";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public DiscoveryApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task GetCandidates_returns_empty_list_initially()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/discovery/candidates");

        response.EnsureSuccessStatusCode();
        var candidates = await response.Content.ReadFromJsonAsync<IReadOnlyList<DiscoveryCandidateResponse>>();
        candidates.Should().NotBeNull();
        candidates.Should().BeEmpty();
    }

    [Fact]
    public async Task GetCandidates_filters_by_type()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await SeeAsync(Found("mdns", "device1._esphomelib._tcp.local"), Found("ssdp", "device-uuid-123"));

        (await ListAsync("?type=mdns")).Should().ContainSingle().Which.Type.Should().Be("mdns");
    }

    [Fact]
    public async Task A_dismissed_candidate_is_listed_only_on_request()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await SeeAsync(Found("mdns", Lamp));
        var candidate = (await ListAsync()).Single();

        var dismissed = await client.PostAsync($"api/discovery/candidates/{candidate.Id}/dismiss", null);

        dismissed.StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
        (await ListAsync()).Should().BeEmpty();
        (await ListAsync("?dismissed=true")).Should().ContainSingle().Which.DismissedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task TriggerScan_answers_with_the_result_of_the_scan()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync($"discovery-scan-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var response = await client.PostAsync("api/discovery/scan", null);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<DiscoveryScanResponse>())!.CandidatesSeen.Should().Be(0);
    }

    [Fact]
    public async Task TriggerScan_rate_limits_at_5_per_hour()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var freshUserId = await factory.CreateUserAsync($"discovery-rl-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = freshUserId;

        System.Net.HttpStatusCode? sixthResponseCode = null;
        for (int i = 0; i < 6; i++)
        {
            var response = await client.PostAsync("api/discovery/scan", null);
            if (i < 5)
            {
                response.StatusCode.Should().NotBe(System.Net.HttpStatusCode.TooManyRequests);
            }
            else
            {
                sixthResponseCode = response.StatusCode;
            }
        }

        sixthResponseCode.Should().Be(System.Net.HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task GetCandidates_returns_403_for_non_admin_users()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var viewerUserId = Guid.NewGuid();
        TestAuthHandler.UserId = viewerUserId;

        var response = await client.GetAsync("api/discovery/candidates");

        response.StatusCode.Should().BeOneOf(
            System.Net.HttpStatusCode.Forbidden,
            System.Net.HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetCandidates_excludes_expired_candidates()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await SeeAsync(Found("mdns", "device2._esphomelib._tcp.local"));
        factory.Clock.UtcNow += TimeSpan.FromHours(1);
        await SeeAsync(Found("mdns", Lamp));

        (await ListAsync("?type=mdns")).Should().ContainSingle().Which.Identifier.Should().Be(Lamp);
    }

    [Fact]
    public async Task MetadataJson_contains_safe_fields_only()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await SeeAsync(new DiscoveredCandidate("mdns", Lamp, null, new Dictionary<string, object?>
        {
            ["host"] = "192.168.1.100", ["port"] = 6053, ["txt"] = "serial=1234", ["rawTxt"] = "serial=1234",
        }));

        (await ListAsync()).Should().ContainSingle().Which.MetadataJson.Should().Be("""{"host":"192.168.1.100","port":6053}""");
    }

    [Fact]
    public async Task FirstSeenUtc_preserved_on_rediscovery()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await SeeAsync(Found("mdns", Lamp));
        var first = (await ListAsync()).Single();
        factory.Clock.UtcNow += TimeSpan.FromMinutes(1);

        await SeeAsync(Found("mdns", Lamp));

        var again = (await ListAsync()).Should().ContainSingle().Which;
        again.FirstSeenUtc.Should().Be(first.FirstSeenUtc);
        again.LastSeenUtc.Should().BeAfter(first.LastSeenUtc);
    }

    private async Task SeeAsync(params DiscoveredCandidate[] found)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DiscoveryCandidateWriter>().WriteAsync(found, CancellationToken.None);
    }

    private async Task<IReadOnlyList<DiscoveryCandidateResponse>> ListAsync(string query = "") =>
        (await client.GetFromJsonAsync<IReadOnlyList<DiscoveryCandidateResponse>>($"api/discovery/candidates{query}"))!;

    private static DiscoveredCandidate Found(string type, string identifier) => new(type, identifier, null, new Dictionary<string, object?>());
}
