using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AdminPersonalAccessTokensApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient adminClient;

    public AdminPersonalAccessTokensApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        adminClient = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> ArrangeAdminUserAsync()
    {
        var adminUserId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminUserId;
        return adminUserId;
    }

    private async Task<(Guid userId, HttpClient client)> ArrangeTargetUserWithTokensAsync(int tokenCount = 1)
    {
        var targetUserId = await factory.CreateUserAsync($"target-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var targetClient = factory.CreateClient();

        TestAuthHandler.UserId = targetUserId;

        for (var i = 0; i < tokenCount; i++)
        {
            var createResponse = await targetClient.PostAsJsonAsync(
                "/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest($"target-token-{i}", null));
            createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        return (targetUserId, targetClient);
    }

    [Fact]
    public async Task Admin_GET_lists_tokens_scoped_to_target_user()
    {
        var (targetUserId, _) = await ArrangeTargetUserWithTokensAsync(tokenCount: 2);

        var otherUserId = await factory.CreateUserAsync($"other-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = otherUserId;
        var otherClient = factory.CreateClient();
        var otherCreate = await otherClient.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("other-token", null));
        otherCreate.StatusCode.Should().Be(HttpStatusCode.Created);
        var otherResult = await otherCreate.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();

        await ArrangeAdminUserAsync();

        var response = await adminClient.GetAsync($"/api/admin/users/{targetUserId}/tokens");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var tokens = await response.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        tokens.Should().NotBeNull();
        tokens!.Should().HaveCount(2);
        tokens.Should().NotBeEmpty().And.AllSatisfy(t => t.Should().NotBeNull());

        tokens.Should().NotContain(t => t.Id == otherResult!.Id);
    }

    [Fact]
    public async Task Admin_GET_includes_both_active_and_revoked_tokens()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 2);

        TestAuthHandler.UserId = targetUserId;
        var listResponse = await targetClient.GetAsync("/api/users/me/tokens");
        var tokenList = await listResponse.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        var firstTokenId = tokenList![0].Id;
        await targetClient.DeleteAsync($"/api/users/me/tokens/{firstTokenId}");

        await ArrangeAdminUserAsync();

        var response = await adminClient.GetAsync($"/api/admin/users/{targetUserId}/tokens");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var tokens = await response.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        tokens.Should().HaveCount(2);
        tokens!.Count(t => t.RevokedAtUtc != null).Should().Be(1);
        tokens.Count(t => t.RevokedAtUtc == null).Should().Be(1);
    }

    [Fact]
    public async Task Admin_GET_response_never_contains_raw_token_or_hash()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        TestAuthHandler.UserId = (await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId));

        await ArrangeAdminUserAsync();

        var response = await adminClient.GetAsync($"/api/admin/users/{targetUserId}/tokens");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(body);
        foreach (var tokenElement in doc.RootElement.EnumerateArray())
        {
            foreach (var property in tokenElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    var val = property.Value.GetString() ?? string.Empty;
                    if (val.StartsWith("pat_", StringComparison.OrdinalIgnoreCase))
                    {
                        val.Should().HaveLength(8,
                            because: $"field '{property.Name}' must only expose the 8-char prefix, not the raw token");
                    }
                }
            }
        }
    }

    [Fact]
    public async Task Admin_DELETE_single_revokes_token_and_emits_audit_with_single_scope()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        TestAuthHandler.UserId = targetUserId;
        var tokenList = (await (await targetClient.GetAsync("/api/users/me/tokens")).Content
            .ReadFromJsonAsync<List<PersonalAccessTokenResponse>>())!;
        var tokenId = tokenList[0].Id;

        var adminUserId = await ArrangeAdminUserAsync();

        var deleteResponse = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/tokens/{tokenId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        TestAuthHandler.UserId = targetUserId;
        var afterList = await (await targetClient.GetAsync("/api/users/me/tokens")).Content
            .ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        afterList![0].RevokedAtUtc.Should().NotBeNull();

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditEntry = await dbContext.AuditEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.EventType == "auth.pat.admin_revoked" && e.UserId == adminUserId);

        auditEntry.Should().NotBeNull();
        auditEntry!.MetadataJson.Should().NotBeNull();

        using var doc = JsonDocument.Parse(auditEntry.MetadataJson!);
        doc.RootElement.GetProperty("scope").GetString().Should().Be("single");
        doc.RootElement.GetProperty("tokenId").GetString().Should().Be(tokenId.ToString());

        auditEntry.MetadataJson.Should().NotContain("pat_AAAA");
        auditEntry.MetadataJson!.Length.Should().BeLessThan(500);
    }

    [Fact]
    public async Task Admin_DELETE_all_revokes_all_active_tokens_and_emits_audit_with_all_scope()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 3);

        TestAuthHandler.UserId = targetUserId;
        var tokensBefore = await (await targetClient.GetAsync("/api/users/me/tokens")).Content
            .ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        tokensBefore!.Should().HaveCount(3);
        var tokenIdsBefore = tokensBefore.Select(t => t.Id).ToHashSet();

        var adminUserId = await ArrangeAdminUserAsync();

        var deleteResponse = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/tokens");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        TestAuthHandler.UserId = targetUserId;
        var tokensAfter = await (await targetClient.GetAsync("/api/users/me/tokens")).Content
            .ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        tokensAfter!.Should().NotBeEmpty().And.AllSatisfy(t => t.RevokedAtUtc.Should().NotBeNull());

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditEntry = await dbContext.AuditEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.EventType == "auth.pat.admin_revoked" && e.UserId == adminUserId);

        auditEntry.Should().NotBeNull();
        var doc = JsonDocument.Parse(auditEntry!.MetadataJson!);
        doc.RootElement.GetProperty("scope").GetString().Should().Be("all");
        doc.RootElement.GetProperty("revokedCount").GetInt32().Should().Be(3);

        var revokedIds = doc.RootElement
            .GetProperty("revokedTokenIds")
            .EnumerateArray()
            .Select(e => Guid.Parse(e.GetString()!))
            .ToHashSet();
        revokedIds.Should().BeEquivalentTo(tokenIdsBefore);
    }

    [Fact]
    public async Task Admin_DELETE_all_is_idempotent_when_no_active_tokens()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        TestAuthHandler.UserId = targetUserId;
        var tokens = await (await targetClient.GetAsync("/api/users/me/tokens")).Content
            .ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        await targetClient.DeleteAsync($"/api/users/me/tokens/{tokens![0].Id}");

        var adminUserId = await ArrangeAdminUserAsync();

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditCountBefore = await dbContext.AuditEntries
            .CountAsync(e => e.EventType == "auth.pat.admin_revoked" && e.UserId == adminUserId);

        var deleteResponse = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/tokens");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var auditCountAfter = await dbContext.AuditEntries
            .CountAsync(e => e.EventType == "auth.pat.admin_revoked" && e.UserId == adminUserId);

        auditCountAfter.Should().Be(auditCountBefore + 1);
        var latestEntry = await dbContext.AuditEntries
            .AsNoTracking()
            .Where(e => e.EventType == "auth.pat.admin_revoked" && e.UserId == adminUserId)
            .OrderByDescending(e => e.CreatedAtUtc)
            .FirstAsync();
        var doc = JsonDocument.Parse(latestEntry.MetadataJson!);
        doc.RootElement.GetProperty("revokedCount").GetInt32().Should().Be(0);
        doc.RootElement.GetProperty("revokedTokenIds").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Bearer_PAT_caller_cannot_use_admin_GET_endpoint()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        TestAuthHandler.UserId = targetUserId;
        var createResp = await targetClient.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("pat-for-admin", null));
        var issue = await createResp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issue!.Token;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.GetAsync($"/api/admin/users/{targetUserId}/tokens");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Bearer_PAT_caller_cannot_use_admin_DELETE_single_endpoint()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        TestAuthHandler.UserId = targetUserId;
        var tokenList = await (await targetClient.GetAsync("/api/users/me/tokens")).Content
            .ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        var tokenId = tokenList![0].Id;

        var createResp = await targetClient.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("pat-for-admin-delete", null));
        var issue = await createResp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issue!.Token;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.DeleteAsync($"/api/admin/users/{targetUserId}/tokens/{tokenId}");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Bearer_PAT_caller_cannot_use_admin_DELETE_all_endpoint()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        TestAuthHandler.UserId = targetUserId;
        var createResp = await targetClient.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("pat-for-admin-delete-all", null));
        var issue = await createResp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issue!.Token;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.DeleteAsync($"/api/admin/users/{targetUserId}/tokens");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Non_admin_user_cannot_GET_another_users_tokens()
    {
        var (targetUserId, _) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        var nonAdminId = await factory.CreateUserAsync($"nonadmin-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = nonAdminId;

        var response = await adminClient.GetAsync($"/api/admin/users/{targetUserId}/tokens");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Non_admin_user_cannot_DELETE_single_token()
    {
        var (targetUserId, targetClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        TestAuthHandler.UserId = targetUserId;
        var tokenList = await (await targetClient.GetAsync("/api/users/me/tokens")).Content
            .ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        var tokenId = tokenList![0].Id;

        var nonAdminId = await factory.CreateUserAsync($"nonadmin2-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = nonAdminId;

        var response = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/tokens/{tokenId}");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Non_admin_user_cannot_DELETE_all_tokens()
    {
        var (targetUserId, _) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);

        var nonAdminId = await factory.CreateUserAsync($"nonadmin3-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = nonAdminId;

        var response = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/tokens");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_DELETE_single_with_mismatched_user_returns_404_and_does_not_revoke_token()
    {
        var (userAId, userAClient) = await ArrangeTargetUserWithTokensAsync(tokenCount: 1);
        TestAuthHandler.UserId = userAId;
        var userATokens = await (await userAClient.GetAsync("/api/users/me/tokens")).Content
            .ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        var userATokenId = userATokens![0].Id;

        var userBId = await factory.CreateUserAsync($"userB-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync($"/api/admin/users/{userBId}/tokens/{userATokenId}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var token = await dbContext.PersonalAccessTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == userATokenId);
        token.Should().NotBeNull();
        token!.RevokedAtUtc.Should().BeNull("the cross-user revoke must have been silently blocked by the service's userId scoping");
    }

    [Fact]
    public async Task Admin_GET_unknown_user_returns_404()
    {
        await ArrangeAdminUserAsync();

        var response = await adminClient.GetAsync($"/api/admin/users/{Guid.NewGuid()}/tokens");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Admin_DELETE_single_unknown_user_returns_404()
    {
        await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync($"/api/admin/users/{Guid.NewGuid()}/tokens/{Guid.NewGuid()}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Admin_DELETE_all_unknown_user_returns_404()
    {
        await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync($"/api/admin/users/{Guid.NewGuid()}/tokens");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
