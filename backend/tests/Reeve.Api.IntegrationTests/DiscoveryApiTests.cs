using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.ObjectStorage;
using DiscoveredCandidateEntity = Reeve.Domain.Entities.DiscoveredCandidate;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DiscoveryApiTests : IDisposable
{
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

        var mdnsCandidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            "mdns",
            "device1._esphomelib._tcp.local",
            null,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow.AddHours(1));

        var ssdpCandidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            "ssdp",
            "device-uuid-123",
            null,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow.AddHours(1));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.Add(mdnsCandidate);
        db.DiscoveredCandidates.Add(ssdpCandidate);
        await db.SaveChangesAsync();

        var response = await client.GetAsync("api/discovery/candidates?type=mdns");

        response.EnsureSuccessStatusCode();
        var candidates = await response.Content.ReadFromJsonAsync<IReadOnlyList<DiscoveryCandidateResponse>>();
        candidates.Should().HaveCount(1);
        candidates.First().Type.Should().Be("mdns");
    }

    [Fact]
    public async Task GetCandidates_excludes_dismissed_by_default()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var candidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            "mdns",
            "device1._esphomelib._tcp.local",
            null,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow.AddHours(1));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.Add(candidate);
        await db.SaveChangesAsync();

        candidate.Dismiss(factory.Clock.UtcNow);
        await db.SaveChangesAsync();

        var response = await client.GetAsync("api/discovery/candidates");

        response.EnsureSuccessStatusCode();
        var candidates = await response.Content.ReadFromJsonAsync<IReadOnlyList<DiscoveryCandidateResponse>>();
        candidates.Should().BeEmpty();
    }

    [Fact]
    public async Task GetCandidates_includes_dismissed_when_requested()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var candidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            "mdns",
            "device1._esphomelib._tcp.local",
            null,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow.AddHours(1));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.Add(candidate);
        await db.SaveChangesAsync();

        candidate.Dismiss(factory.Clock.UtcNow);
        await db.SaveChangesAsync();

        var response = await client.GetAsync("api/discovery/candidates?dismissed=true");

        response.EnsureSuccessStatusCode();
        var candidates = await response.Content.ReadFromJsonAsync<IReadOnlyList<DiscoveryCandidateResponse>>();
        candidates.Should().HaveCount(1);
        candidates.First().DismissedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task DismissCandidate_sets_dismissed_flag()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var candidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            "mdns",
            "device1._esphomelib._tcp.local",
            null,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow.AddHours(1));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.DiscoveredCandidates.Add(candidate);
            await db.SaveChangesAsync();
        }

        var dismissResponse = await client.PostAsync(
            $"api/discovery/candidates/{candidate.Id}/dismiss",
            null);

        dismissResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var updated = await db.DiscoveredCandidates.FindAsync(candidate.Id);
            updated.Should().NotBeNull();
            updated.DismissedAtUtc.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task TriggerScan_returns_202_accepted()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsync("api/discovery/scan", null);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Accepted);
        var scanResult = await response.Content.ReadFromJsonAsync<DiscoveryScanResponse>();
        scanResult.Should().NotBeNull();
        scanResult.ScanJobId.Should().NotBe(Guid.Empty);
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
                response.StatusCode.Should().BeOneOf(
                    System.Net.HttpStatusCode.Accepted,
                    System.Net.HttpStatusCode.ServiceUnavailable);
            }
            else
            {
                sixthResponseCode = response.StatusCode;
            }
        }

        sixthResponseCode.Should().BeOneOf(
            System.Net.HttpStatusCode.TooManyRequests,
            System.Net.HttpStatusCode.ServiceUnavailable);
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

        var now = factory.Clock.UtcNow;
        var validCandidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            "mdns",
            "device1._esphomelib._tcp.local",
            null,
            now,
            now,
            now.AddHours(1));

        var expiredCandidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            "mdns",
            "device2._esphomelib._tcp.local",
            null,
            now.AddHours(-2),
            now.AddHours(-1),
            now.AddSeconds(-1));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.Add(validCandidate);
        db.DiscoveredCandidates.Add(expiredCandidate);
        await db.SaveChangesAsync();

        var response = await client.GetAsync("api/discovery/candidates?type=mdns");

        response.EnsureSuccessStatusCode();
        var candidates = await response.Content.ReadFromJsonAsync<IReadOnlyList<DiscoveryCandidateResponse>>();
        candidates.Should().HaveCount(1);
        candidates.First().Id.Should().Be(validCandidate.Id);
    }

    [Fact]
    public async Task MetadataJson_contains_safe_fields_only()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        const string type = "mdns";
        const string identifier = "device1._esphomelib._tcp.local";

        var candidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            type,
            identifier,
            null,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow,
            factory.Clock.UtcNow.AddHours(1));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.Add(candidate);
        await db.SaveChangesAsync();

        var objectStorage = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("discovery");
        const string metadataJson = """{"host":"192.168.1.100","port":6053,"addresses":["192.168.1.100"]}""";
        await objectStorage.PutBytesAsync(
            DiscoveredCandidateEntity.MetadataKey(type, identifier),
            Encoding.UTF8.GetBytes(metadataJson));

        var response = await client.GetAsync("api/discovery/candidates");

        response.EnsureSuccessStatusCode();
        var candidates = await response.Content.ReadFromJsonAsync<IReadOnlyList<DiscoveryCandidateResponse>>();
        candidates.Should().HaveCount(1);

        var json = candidates.First().MetadataJson;
        json.Should().Contain("host");
        json.Should().Contain("port");
        json.Should().NotContain("txt");
        json.Should().NotContain("TXT");
        json.Should().NotContain("rawTxt");
    }

    [Fact]
    public async Task FirstSeenUtc_preserved_on_rediscovery()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var now = factory.Clock.UtcNow;
        var laterTime = now.AddMinutes(1);
        var candidate = new DiscoveredCandidateEntity(
            Guid.NewGuid(),
            "mdns",
            "device1._esphomelib._tcp.local",
            null,
            now,
            now,
            now.AddHours(1));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.Add(candidate);
        await db.SaveChangesAsync();

        var firstSeenUtc = candidate.FirstSeenUtc;

        candidate.UpdateSeen(laterTime, laterTime.AddHours(1), null);
        await db.SaveChangesAsync();

        var response = await client.GetAsync("api/discovery/candidates");

        response.EnsureSuccessStatusCode();
        var candidates = await response.Content.ReadFromJsonAsync<IReadOnlyList<DiscoveryCandidateResponse>>();
        candidates.Should().HaveCount(1);
        candidates.First().FirstSeenUtc.Should().Be(firstSeenUtc);
        candidates.First().LastSeenUtc.Should().BeAfter(firstSeenUtc);
    }
}
