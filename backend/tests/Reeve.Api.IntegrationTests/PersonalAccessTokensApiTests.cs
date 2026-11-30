using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PersonalAccessTokensApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PersonalAccessTokensApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> ArrangeFreshUserAsync(Guid? roleId = null)
    {
        var userId = await factory.CreateUserAsync($"pat-user-{Guid.NewGuid():N}", roleId ?? SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;
        return userId;
    }

    [Fact]
    public async Task POST_creates_token_and_returns_raw_token_once()
    {
        await ArrangeFreshUserAsync();
        var createRequest = new CreatePersonalAccessTokenRequest("test-token", null);

        var response = await client.PostAsJsonAsync("/api/users/me/tokens", createRequest);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        result.Should().NotBeNull();
        result!.Token.Should().StartWith("pat_");
        result.Token.Should().HaveLength(47);
        result.Prefix.Should().HaveLength(8);
    }

    [Fact]
    public async Task GET_lists_tokens_without_raw_token()
    {
        await ArrangeFreshUserAsync();
        var createRequest = new CreatePersonalAccessTokenRequest("list-test-token", null);
        var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        var issueResult = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issueResult!.Token;

        var listResponse = await client.GetAsync("/api/users/me/tokens");

        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var tokens = await listResponse.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        tokens.Should().HaveCount(1);
        var listedToken = tokens![0];
        listedToken.Prefix.Should().Be(issueResult.Prefix);
        listedToken.Prefix.Should().NotBe(rawToken);
        listedToken.Name.Should().Be("list-test-token");
    }

    [Fact]
    public async Task DELETE_revokes_token()
    {
        await ArrangeFreshUserAsync();
        var createRequest = new CreatePersonalAccessTokenRequest("revoke-test-token", null);
        var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        var issueResult = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var tokenId = issueResult!.Id;

        var revokeResponse = await client.DeleteAsync($"/api/users/me/tokens/{tokenId}");

        revokeResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var listResponse = await client.GetAsync("/api/users/me/tokens");
        var tokens = await listResponse.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        var revokedToken = tokens![0];
        revokedToken.RevokedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Bearer_PAT_can_access_protected_endpoint()
    {
        await ArrangeFreshUserAsync();
        var createRequest = new CreatePersonalAccessTokenRequest("api-test-token", null);
        var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        var issueResult = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issueResult!.Token;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var devicesResponse = await patClient.GetAsync("/api/devices");

        devicesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Revoked_token_returns_401()
    {
        await ArrangeFreshUserAsync();
        var createRequest = new CreatePersonalAccessTokenRequest("revoke-api-token", null);
        var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        var issueResult = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issueResult!.Token;
        var tokenId = issueResult.Id;

        await client.DeleteAsync($"/api/users/me/tokens/{tokenId}");

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");
        var devicesResponse = await patClient.GetAsync("/api/devices");

        devicesResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Malformed_token_returns_401()
    {
        await ArrangeFreshUserAsync();

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", "Bearer pat_short");

        var response = await patClient.GetAsync("/api/devices");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PAT_cannot_create_other_PATs()
    {
        await ArrangeFreshUserAsync();
        var createRequest = new CreatePersonalAccessTokenRequest("restricted-token", null);
        var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        var issueResult = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issueResult!.Token;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");
        var attemptCreateResponse = await patClient.PostAsJsonAsync("/api/users/me/tokens", createRequest);

        attemptCreateResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Rate_limit_enforced_on_token_creation()
    {
        await ArrangeFreshUserAsync();

        for (int i = 0; i < 5; i++)
        {
            var response = await client.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest($"token-{i}", null));
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var rateLimitResponse = await client.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("token-6", null));
        rateLimitResponse.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Two_users_token_lists_are_isolated()
    {
        var user1Id = await factory.CreateUserAsync($"user1-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var user2Id = await factory.CreateUserAsync($"user2-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var user1Client = factory.CreateClient();
        TestAuthHandler.UserId = user1Id;
        var user1CreateResponse = await user1Client.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("user1-token", null));
        var user1Result = await user1CreateResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();

        var user2Client = factory.CreateClient();
        TestAuthHandler.UserId = user2Id;
        var user2CreateResponse = await user2Client.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("user2-token", null));
        var user2Result = await user2CreateResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();

        TestAuthHandler.UserId = user1Id;
        var user1ListResponse = await user1Client.GetAsync("/api/users/me/tokens");
        var user1Tokens = await user1ListResponse.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();

        TestAuthHandler.UserId = user2Id;
        var user2ListResponse = await user2Client.GetAsync("/api/users/me/tokens");
        var user2Tokens = await user2ListResponse.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();

        user1Tokens.Should().HaveCount(1);
        user1Tokens![0].Name.Should().Be("user1-token");
        user2Tokens.Should().HaveCount(1);
        user2Tokens![0].Name.Should().Be("user2-token");

        user1Tokens.Should().NotContain(t => t.Id == user2Result!.Id);
        user2Tokens.Should().NotContain(t => t.Id == user1Result!.Id);
    }

    [Fact]
    public async Task Tokens_persist_in_database()
    {
        await ArrangeFreshUserAsync();
        var createRequest = new CreatePersonalAccessTokenRequest("persistent-token", null);
        var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        var issueResult = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issueResult!.Token;

        var listResponse = await client.GetAsync("/api/users/me/tokens");
        var tokens = await listResponse.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        tokens.Should().HaveCount(1);

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");
        var devicesResponse = await patClient.GetAsync("/api/devices");

        devicesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PAT_to_route_requiring_missing_permission_returns_403()
    {
        var restrictedUserId = await ArrangeFreshUserAsync(SeedIds.HouseholdMemberRoleId);

        var createResponse = await client.PostAsJsonAsync(
            "/api/users/me/tokens",
            new CreatePersonalAccessTokenRequest("ac-f7-token", null));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var issueResult = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issueResult!.Token;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");
        var response = await patClient.GetAsync("/api/automations");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _ = restrictedUserId;
    }

    [Fact]
    public async Task Expired_PAT_returns_401()
    {
        await ArrangeFreshUserAsync();

        var createResponse = await client.PostAsJsonAsync(
            "/api/users/me/tokens",
            new CreatePersonalAccessTokenRequest("ac-f4-expired", null));
        var issueResult = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issueResult!.Token;
        var tokenId = issueResult.Id;

        var expiredAt = factory.Clock.UtcNow.AddHours(-1);
        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.ReeveDbContext>();
            var token = await dbContext.PersonalAccessTokens.SingleAsync(t => t.Id == tokenId);
            dbContext.Entry(token).Property(t => t.ExpiresAtUtc).CurrentValue = expiredAt;
            await dbContext.SaveChangesAsync();
        }

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");
        var devicesResponse = await patClient.GetAsync("/api/devices");

        devicesResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
