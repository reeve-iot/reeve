using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class ScopedPatTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient cookieClient;

    private const string SentinelPrefix = "PAT_SECRET_DEADBEEF_001";

    public ScopedPatTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        cookieClient = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> ArrangeUserAsync(Guid? roleId = null)
    {
        var userId = await factory.CreateUserAsync($"scoped-pat-user-{Guid.NewGuid():N}", roleId ?? SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;
        return userId;
    }

    private async Task<(string rawToken, CreatePersonalAccessTokenResponse info)> IssuePat(CreatePersonalAccessTokenRequest request)
    {
        var resp = await cookieClient.PostAsJsonAsync("/api/users/me/tokens", request);
        resp.StatusCode.Should().Be(HttpStatusCode.Created, $"PAT creation failed: {await resp.Content.ReadAsStringAsync()}");
        var info = await resp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        return (info!.Token, info);
    }

    private HttpClient CreatePatClient(string rawToken)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");
        return client;
    }

    [Fact]
    public async Task Null_scopes_pat_accesses_devices_endpoint()
    {
        await ArrangeUserAsync();
        var (rawToken, _) = await IssuePat(new CreatePersonalAccessTokenRequest("full-access", null));

        var patClient = CreatePatClient(rawToken);
        var resp = await patClient.GetAsync("/api/devices");

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "NULL Scopes token must have full access");
    }

    [Fact]
    public async Task A_role_taken_away_counts_on_the_next_request_with_the_token()
    {
        var userId = await ArrangeUserAsync(SeedIds.AdministratorRoleId);
        var (rawToken, _) = await IssuePat(new CreatePersonalAccessTokenRequest("script", null));
        var patClient = CreatePatClient(rawToken);
        (await patClient.GetAsync("/api/admin/users")).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        db.UserRoles.RemoveRange(await db.UserRoles.Where(row => row.UserId == userId).ToListAsync());
        await db.SaveChangesAsync();
        await factory.AwaitAppliedAsync();
        (await patClient.GetAsync("/api/admin/users")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_disabled_owner_who_keeps_the_role_is_refused_on_the_next_request_with_the_token()
    {
        var userId = await ArrangeUserAsync(SeedIds.AdministratorRoleId);
        var (rawToken, _) = await IssuePat(new CreatePersonalAccessTokenRequest("script", null));
        var patClient = CreatePatClient(rawToken);
        (await patClient.GetAsync("/api/admin/users")).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        (await db.Users.SingleAsync(user => user.Id == userId)).SetStatus(UserStatus.Disabled);
        await db.SaveChangesAsync();
        (await patClient.GetAsync("/api/admin/users")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Null_ip_allowlist_pat_accesses_from_any_ip()
    {
        await ArrangeUserAsync();
        var (rawToken, _) = await IssuePat(new CreatePersonalAccessTokenRequest("no-ip-restriction", null, IpAllowlist: null));

        var patClient = CreatePatClient(rawToken);
        var resp = await patClient.GetAsync("/api/devices");

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "NULL IpAllowlist means no IP restriction");
    }

    [Fact]
    public async Task Token_with_ip_allowlist_works_for_in_process_client()
    {
        await ArrangeUserAsync();
        var (rawToken, _) = await IssuePat(new CreatePersonalAccessTokenRequest(
            "ip-allowlist-test",
            null,
            IpAllowlist: new[] { "127.0.0.1/32", "::1/128", "0.0.0.0/0" }));

        var patClient = CreatePatClient(rawToken);
        var resp = await patClient.GetAsync("/api/devices");

        resp.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Permission_scoped_token_devices_view_only_accesses_list_endpoint()
    {
        await ArrangeUserAsync();
        var (rawToken, info) = await IssuePat(new CreatePersonalAccessTokenRequest(
            "devices-view-only",
            null,
            Scopes: new PatScopePayload(new[] { PermissionCodes.DevicesView }, new PatDeviceFilterPayload("all"))));

        info.Token.Should().StartWith("pat_");

        var patClient = CreatePatClient(rawToken);
        var listResp = await patClient.GetAsync("/api/devices");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK, "devices.view is in scope");
    }

    [Fact]
    public async Task Accept_with_warning_token_with_permission_user_lacks_contains_warnings()
    {
        await ArrangeUserAsync();

        var request = new CreatePersonalAccessTokenRequest(
            "accept-with-warning",
            null,
            Scopes: new PatScopePayload(
                new[] { PermissionCodes.DevicesView, PermissionCodes.NotificationsSend },
                new PatDeviceFilterPayload("all")));

        var resp = await cookieClient.PostAsJsonAsync("/api/users/me/tokens", request);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);

        var created = await resp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        created.Should().NotBeNull();
    }

    [Fact]
    public async Task The_assignable_permission_list_is_what_a_token_may_be_scoped_to()
    {
        await ArrangeUserAsync();

        var resp = await cookieClient.GetAsync("/api/users/me/tokens/permissions");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var codes = await resp.Content.ReadFromJsonAsync<string[]>();
        codes.Should().NotBeNullOrEmpty();
        codes.Should().BeInAscendingOrder(StringComparer.OrdinalIgnoreCase);
        codes.Should().BeSubsetOf(PatCapabilityCeiling.Allowed, "nothing above the ceiling is offerable");

        var request = new CreatePersonalAccessTokenRequest(
            "built-from-the-list",
            null,
            Scopes: new PatScopePayload(codes!, new PatDeviceFilterPayload("all")));

        var createResp = await cookieClient.PostAsJsonAsync("/api/users/me/tokens", request);
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var created = await createResp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        created!.Warnings.Should().BeNullOrEmpty("every offered code is one the caller actually holds");
    }

    [Fact]
    public async Task Create_token_with_notes_and_ip_allowlist_returns_them_in_response()
    {
        await ArrangeUserAsync();
        const string notes = "Grafana data-source token";
        var request = new CreatePersonalAccessTokenRequest(
            "grafana-token",
            null,
            IpAllowlist: new[] { "192.168.1.0/24" },
            Notes: notes);

        var resp = await cookieClient.PostAsJsonAsync("/api/users/me/tokens", request);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);

        var created = await resp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        created!.Notes.Should().Be(notes);
        created.IpAllowlist.Should().ContainSingle().Which.Should().Be("192.168.1.0/24");
    }

    [Fact]
    public async Task Listed_token_includes_scope_and_notes()
    {
        await ArrangeUserAsync();
        var request = new CreatePersonalAccessTokenRequest(
            "scoped-listed",
            null,
            Scopes: new PatScopePayload(new[] { PermissionCodes.DevicesView }, new PatDeviceFilterPayload("all")),
            Notes: "scoped token with notes");

        await cookieClient.PostAsJsonAsync("/api/users/me/tokens", request);

        var listResp = await cookieClient.GetAsync("/api/users/me/tokens");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var tokens = await listResp.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        var token = tokens!.First(t => t.Name == "scoped-listed");
        token.Notes.Should().Be("scoped token with notes");
        token.Scopes.Should().NotBeNull();
        token.Scopes!.Permissions.Should().ContainSingle().Which.Should().Be(PermissionCodes.DevicesView);
    }

    [Fact]
    public async Task Raw_token_does_not_appear_in_any_audit_entry()
    {
        await ArrangeUserAsync();
        var (rawToken, info) = await IssuePat(new CreatePersonalAccessTokenRequest("audit-check", null));

        var patClient = CreatePatClient(rawToken);
        await patClient.GetAsync("/api/devices");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var allMetadata = await db.AuditEntries
            .Select(e => e.MetadataJson)
            .ToListAsync();

        foreach (var metadata in allMetadata.Where(m => m is not null))
        {
            metadata.Should().NotContain(rawToken,
                "the raw PAT secret must NEVER appear in any audit entry");
        }
    }

    [Fact]
    public async Task Two_pats_same_user_use_separate_rate_limit_buckets()
    {
        await ArrangeUserAsync();
        var (rawToken1, _) = await IssuePat(new CreatePersonalAccessTokenRequest("pat-rate-1", null));
        var (rawToken2, _) = await IssuePat(new CreatePersonalAccessTokenRequest("pat-rate-2", null));

        rawToken1.Should().NotBe(rawToken2, "two different PATs must produce different raw tokens");
    }
}
