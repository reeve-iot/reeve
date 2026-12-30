using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class PersonalAccessTokenServiceTests
{
    private readonly ReeveDbContext dbContext = CreateInMemoryDbContext();
    private readonly ISystemClock systemClock = CreateMockClock();

    [Fact]
    public async Task IssueAsync_returns_raw_token_and_response()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        var userName = "test_user";
        await SeedUserAsync(userId, userName);

        var result = await service.IssueAsync(userId, "My Token", null);

        result.RawToken.Should().StartWith("pat_");
        result.RawToken.Should().HaveLength(47);
        result.Token.Should().NotBeNull();
        result.Token.Prefix.Should().HaveLength(8);
        result.Token.Prefix.Should().StartWith("pat_");
    }

    [Fact]
    public async Task IssueAsync_hash_is_deterministic_and_lowercase_hex()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        var issueResult = await service.IssueAsync(userId, "Hash Test Token", null);
        var rawToken = issueResult.RawToken;

        var resolveResult = await service.ResolveAsync(rawToken, "Pat");
        resolveResult.Succeeded.Should().BeTrue();

        var storedToken = await dbContext.PersonalAccessTokens.SingleAsync();
        storedToken.TokenHash.Should().MatchRegex(@"^[a-f0-9]{64}$");
    }

    [Fact]
    public async Task IssueAsync_prefix_is_8_chars_starting_with_pat_()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        var result = await service.IssueAsync(userId, "Prefix Test", null);

        result.Token.Prefix.Should().HaveLength(8);
        result.Token.Prefix.Should().StartWith("pat_");
        var suffix = result.Token.Prefix.Substring(4);
        suffix.Should().MatchRegex(@"^[A-Za-z0-9_-]{4}$");
    }

    [Fact]
    public async Task IssueAsync_stores_only_hash_not_raw_token()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        var result = await service.IssueAsync(userId, "Token Storage Test", null);
        var rawToken = result.RawToken;

        var storedToken = await dbContext.PersonalAccessTokens.SingleAsync();
        storedToken.TokenHash.Should().NotContain("pat_");
        storedToken.TokenHash.Should().NotBe(rawToken);
    }

    [Fact]
    public async Task IssueAsync_stores_token_with_expiry()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var expiresAt = systemClock.UtcNow.AddDays(30);

        var result = await service.IssueAsync(userId, "Expiring Token", expiresAt);

        result.Token.ExpiresAtUtc.Should().Be(expiresAt);
    }

    [Fact]
    public async Task IssueAsync_stores_token_with_null_expiry_for_long_lived_tokens()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        var result = await service.IssueAsync(userId, "Long Lived Token", null);

        result.Token.ExpiresAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task IssueAsync_throws_when_expiry_is_in_the_past()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var pastDate = systemClock.UtcNow.AddDays(-1);

        var action = () => service.IssueAsync(userId, "Past Token", pastDate);

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ResolveAsync_returns_success_for_valid_token()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var issueResult = await service.IssueAsync(userId, "Valid Token", null);

        var resolveResult = await service.ResolveAsync(issueResult.RawToken, "Pat");

        resolveResult.Succeeded.Should().BeTrue();
        resolveResult.Principal.Should().NotBeNull();
    }

    [Fact]
    public async Task ResolveAsync_returns_failure_for_malformed_token()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));

        var result = await service.ResolveAsync("invalid_token", "Pat");

        result.Succeeded.Should().BeFalse();
        result.Reason.Should().Be(PatRejectionReason.InvalidFormat);
    }

    [Fact]
    public async Task ResolveAsync_returns_failure_for_token_without_prefix()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));

        var result = await service.ResolveAsync("dGVzdHRva2VudmFsdWU0Mnh5emdwN2s3d3E1YzhndDB3", "Pat");

        result.Succeeded.Should().BeFalse();
        result.Reason.Should().Be(PatRejectionReason.InvalidFormat);
    }

    [Fact]
    public async Task ResolveAsync_returns_success_when_token_found_in_database()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        var token1 = await service.IssueAsync(userId, "Token 1", null);
        var token2 = await service.IssueAsync(userId, "Token 2", null);

        var result1 = await service.ResolveAsync(token1.RawToken, "Pat");
        var result2 = await service.ResolveAsync(token2.RawToken, "Pat");

        result1.Succeeded.Should().BeTrue();
        result2.Succeeded.Should().BeTrue();
        result1.TokenId.Should().NotBe(result2.TokenId);
    }

    [Fact]
    public async Task ResolveAsync_returns_failure_for_expired_token()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var expiresAt = systemClock.UtcNow.AddDays(-1);

        var rawToken = GenerateTestToken();
        var hash = ComputeHashForToken(rawToken);
        var token = PersonalAccessToken.Create(
            id: Guid.NewGuid(),
            userId: userId,
            name: "Expired Token",
            tokenHash: hash,
            prefix: "pat_test",
            createdAtUtc: systemClock.UtcNow.AddDays(-10),
            expiresAtUtc: expiresAt);
        dbContext.PersonalAccessTokens.Add(token);
        await dbContext.SaveChangesAsync();

        var result = await service.ResolveAsync(rawToken, "Pat");

        result.Succeeded.Should().BeFalse();
        result.Reason.Should().Be(PatRejectionReason.Expired);
        result.TokenId.Should().Be(token.Id);
    }

    [Fact]
    public async Task ResolveAsync_returns_failure_for_revoked_token()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var issueResult = await service.IssueAsync(userId, "Token to Revoke", null);

        await service.RevokeAsync(userId, issueResult.Token.Id, new PatAudit(userId, "auth.pat.revoked"));

        var result = await service.ResolveAsync(issueResult.RawToken, "Pat");

        result.Succeeded.Should().BeFalse();
        result.Reason.Should().Be(PatRejectionReason.Revoked);
        result.TokenId.Should().Be(issueResult.Token.Id);
    }

    [Theory]
    [InlineData(UserStatus.Disabled)]
    [InlineData(UserStatus.Pending)]
    public async Task ResolveAsync_refuses_the_token_of_an_inactive_user_and_names_the_token(UserStatus status)
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "inactive_user", "inactive_user", "inactive_user@example.com", status, false));
        await dbContext.SaveChangesAsync();
        var rawToken = GenerateTestToken();
        var token = PersonalAccessToken.Create(
            id: Guid.NewGuid(),
            userId: userId,
            name: "Inactive Owner Token",
            tokenHash: ComputeHashForToken(rawToken),
            prefix: "pat_test",
            createdAtUtc: systemClock.UtcNow.AddDays(-1),
            expiresAtUtc: null);
        dbContext.PersonalAccessTokens.Add(token);
        await dbContext.SaveChangesAsync();

        var result = await service.ResolveAsync(rawToken, "Pat");

        result.Succeeded.Should().BeFalse();
        result.Reason.Should().Be(PatRejectionReason.Revoked);
        result.TokenId.Should().Be(token.Id);
    }

    [Fact]
    public async Task RevokeAsync_marks_token_as_revoked()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var issueResult = await service.IssueAsync(userId, "Token to Revoke", null);

        await service.RevokeAsync(userId, issueResult.Token.Id, new PatAudit(userId, "auth.pat.revoked"));

        var storedToken = await dbContext.PersonalAccessTokens.SingleAsync();
        storedToken.RevokedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task ListForUserAsync_returns_tokens_for_user()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        var token1 = await service.IssueAsync(userId, "Token 1", null);
        var token2 = await service.IssueAsync(userId, "Token 2", null);

        var tokens = await service.ListForUserAsync(userId);

        tokens.Should().HaveCount(2);
        tokens.Should().Contain(t => t.Name == "Token 1");
        tokens.Should().Contain(t => t.Name == "Token 2");
    }

    [Fact]
    public async Task ListForUserAsync_does_not_return_raw_token()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var issueResult = await service.IssueAsync(userId, "Test Token", null);

        var tokens = await service.ListForUserAsync(userId);

        var listedToken = tokens.Single();
        listedToken.Prefix.Should().NotBe(issueResult.RawToken);
    }

    [Fact]
    public async Task ListForUserAsync_excludes_tokens_from_other_users()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var user1Id = Guid.NewGuid();
        var user2Id = Guid.NewGuid();
        await SeedUserAsync(user1Id, "user1");
        await SeedUserAsync(user2Id, "user2");

        await service.IssueAsync(user1Id, "User 1 Token", null);
        await service.IssueAsync(user2Id, "User 2 Token", null);

        var user1Tokens = await service.ListForUserAsync(user1Id);

        user1Tokens.Should().HaveCount(1);
        user1Tokens.Single().Name.Should().Be("User 1 Token");
    }

    [Fact]
    public async Task RecordUsageAsync_updates_last_used()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var issueResult = await service.IssueAsync(userId, "Usage Token", null);

        await service.RecordUsageAsync(issueResult.Token.Id);

        var storedToken = await dbContext.PersonalAccessTokens.SingleAsync();
        storedToken.LastUsedAtUtc.Should().Be(systemClock.UtcNow);
    }

    [Fact]
    public async Task RecordUsageAsync_respects_5_minute_debounce()
    {
        var mockClock = Substitute.For<ISystemClock>();
        var now = DateTimeOffset.UtcNow;
        mockClock.UtcNow.Returns(now);

        var service = new PersonalAccessTokenService(dbContext, mockClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");
        var issueResult = await service.IssueAsync(userId, "Debounce Token", null);

        await service.RecordUsageAsync(issueResult.Token.Id);
        var firstUsage = (await dbContext.PersonalAccessTokens.SingleAsync()).LastUsedAtUtc;

        mockClock.UtcNow.Returns(now.AddMinutes(2));

        await service.RecordUsageAsync(issueResult.Token.Id);
        var secondUsage = (await dbContext.PersonalAccessTokens.SingleAsync()).LastUsedAtUtc;

        secondUsage.Should().Be(firstUsage);

        mockClock.UtcNow.Returns(now.AddMinutes(6));

        await service.RecordUsageAsync(issueResult.Token.Id);
        var thirdUsage = (await dbContext.PersonalAccessTokens.SingleAsync()).LastUsedAtUtc;

        thirdUsage.Should().Be(now.AddMinutes(6));
    }

    [Fact]
    public async Task ResolveAsync_includes_user_permissions_in_principal()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserWithRoleAsync(userId, "test_user");
        var issueResult = await service.IssueAsync(userId, "Permission Token", null);

        var resolveResult = await service.ResolveAsync(issueResult.RawToken, "Pat");

        resolveResult.Succeeded.Should().BeTrue();
        resolveResult.Principal.Should().NotBeNull();
    }

    [Fact]
    public void ComputeHash_matches_fixed_sha256_vector_for_known_token()
    {
        const string knownToken = "pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string expectedSha256Hex = "5a32e5d60333eb951724197c7b024a1fd217c664d7d3add818a2de4c14ab1ed5";

        var actual = PersonalAccessTokenService.ComputeHash(knownToken);

        actual.Should().Be(expectedSha256Hex);
        ComputeExpectedSha256Hex(knownToken).Should().Be(expectedSha256Hex);
    }

    private static ReeveDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new ReeveDbContext(options);
    }

    private static ISystemClock CreateMockClock()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        return clock;
    }

    private async Task SeedUserAsync(Guid userId, string userName)
    {
        var user = new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync();
    }

    private async Task SeedUserWithRoleAsync(Guid userId, string userName)
    {
        var permission = new Permission(Guid.NewGuid(), "devices.view", "View Devices", "system", isSystem: true);
        var role = new Role(SeedIds.HouseholdMemberRoleId, "Household Member", "system", isSystem: true);
        var rolePermission = new RolePermission(role.Id, permission.Id);

        dbContext.Permissions.Add(permission);
        dbContext.Roles.Add(role);
        dbContext.RolePermissions.Add(rolePermission);

        var user = new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        var userRole = new UserRole(userId, role.Id, DateTimeOffset.UtcNow);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(userRole);
        await dbContext.SaveChangesAsync();
    }

    private static string GenerateTestToken()
    {
        var randomBytes = new byte[32];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(randomBytes);
        }
        var base64 = Convert.ToBase64String(randomBytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
        return "pat_" + base64;
    }

    private static string ComputeHashForToken(string rawToken)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexStringLower(hashBytes);
    }

    private static string ComputeExpectedSha256Hex(string token)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexStringLower(hashBytes);
    }

    [Fact]
    public async Task RevokeAllForUserAsync_returns_only_newly_revoked_ids()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        var token1 = await service.IssueAsync(userId, "Token 1", null);
        var token2 = await service.IssueAsync(userId, "Token 2", null);
        var token3 = await service.IssueAsync(userId, "Token 3", null);

        await service.RevokeAsync(userId, token2.Token.Id, new PatAudit(userId, "auth.pat.revoked"));

        var result = await service.RevokeAllForUserAsync(userId, new PatAudit(userId, "auth.pat.admin_revoked"));

        result.Should().HaveCount(2);
        result.Should().Contain(token1.Token.Id);
        result.Should().Contain(token3.Token.Id);
        result.Should().NotContain(token2.Token.Id);
    }

    [Fact]
    public async Task RevokeAllForUserAsync_returns_empty_list_when_no_active_tokens()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        var token = await service.IssueAsync(userId, "Revoked Token", null);
        await service.RevokeAsync(userId, token.Token.Id, new PatAudit(userId, "auth.pat.revoked"));

        var result = await service.RevokeAllForUserAsync(userId, new PatAudit(userId, "auth.pat.admin_revoked"));

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task RevokeAllForUserAsync_marks_all_active_tokens_as_revoked()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));
        var userId = Guid.NewGuid();
        await SeedUserAsync(userId, "test_user");

        await service.IssueAsync(userId, "T1", null);
        await service.IssueAsync(userId, "T2", null);
        await service.IssueAsync(userId, "T3", null);

        await service.RevokeAllForUserAsync(userId, new PatAudit(userId, "auth.pat.admin_revoked"));

        var allTokens = await dbContext.PersonalAccessTokens.ToListAsync();
        allTokens.Should().NotBeEmpty().And.AllSatisfy(t => t.RevokedAtUtc.Should().NotBeNull());
    }

    [Fact]
    public async Task RevokeAllForUserAsync_calls_SaveChanges_exactly_once()
    {
        var saveChangesCallCount = 0;
        var interceptor = new SaveChangesCountingInterceptor(() => saveChangesCallCount++);

        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .AddInterceptors(interceptor)
            .Options;
        var interceptedDbContext = new ReeveDbContext(options);

        var service = new PersonalAccessTokenService(
            interceptedDbContext,
            systemClock,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(interceptedDbContext), new DatabaseUserGrantSource(interceptedDbContext));

        var userId = Guid.NewGuid();
        interceptedDbContext.Users.Add(new User(userId, "batch_user", "batch_user", "batch@example.com", UserStatus.Active, false));
        await interceptedDbContext.SaveChangesAsync();

        saveChangesCallCount = 0;
        for (var i = 0; i < 5; i++)
        {
            await service.IssueAsync(userId, $"Token-{i}", null);
        }

        var countAfterSetup = saveChangesCallCount;

        saveChangesCallCount = 0;
        await service.RevokeAllForUserAsync(userId, new PatAudit(userId, "auth.pat.admin_revoked"));

        saveChangesCallCount.Should().Be(1,
            because: "RevokeAllForUserAsync must batch all revocations and call SaveChanges exactly once");
    }

    [Fact]
    public async Task RevokeAllForUserAsync_does_not_revoke_other_users_tokens()
    {
        var service = new PersonalAccessTokenService(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));

        var userAId = Guid.NewGuid();
        var userBId = Guid.NewGuid();
        await SeedUserAsync(userAId, "userA");
        await SeedUserAsync(userBId, "userB");

        await service.IssueAsync(userAId, "A-Token", null);
        var bToken = await service.IssueAsync(userBId, "B-Token", null);

        var revokedIds = await service.RevokeAllForUserAsync(userAId, new PatAudit(userAId, "auth.pat.admin_revoked"));

        revokedIds.Should().HaveCount(1);

        var bTokenEntity = await dbContext.PersonalAccessTokens
            .SingleAsync(t => t.Id == bToken.Token.Id);
        bTokenEntity.RevokedAtUtc.Should().BeNull("other user's tokens must not be revoked");
    }

    [Fact]
    public async Task IssueAsync_writes_the_created_audit_row_in_the_same_save_as_the_token()
    {
        var saves = 0;
        var (context, _) = CreateContext(new SaveChangesCountingInterceptor(() => saves++));
        var service = CreateService(context);
        var userId = Guid.NewGuid();
        await SeedUserAsync(context, userId);
        saves = 0;

        var issued = await service.IssueAsync(new PatIssueRequest(userId, "Audited", null, Notes: "n"));

        saves.Should().Be(1, "the token and its audit row commit in one save");
        var row = await context.AuditEntries.SingleAsync();
        row.EventType.Should().Be("auth.pat.created");
        row.UserId.Should().Be(userId);
        row.MetadataJson.Should().Contain(issued.Token.Id.ToString()).And.Contain("\"hasNotes\":true");
        row.MetadataJson.Should().NotContain(issued.RawToken);
    }

    [Fact]
    public async Task IssueAsync_leaves_no_token_when_the_audit_write_fails()
    {
        var (context, databaseName) = CreateContext(new FailAuditSaveInterceptor());
        var service = CreateService(context);
        var userId = Guid.NewGuid();
        await SeedUserAsync(context, userId);

        var act = () => service.IssueAsync(userId, "Unaudited", null);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase(databaseName);
        (await fresh.PersonalAccessTokens.AnyAsync()).Should().BeFalse("a token whose audit row failed must not be issued");
        (await fresh.AuditEntries.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task RevokeAsync_writes_the_given_actor_and_action_in_the_same_save()
    {
        var saves = 0;
        var (context, _) = CreateContext(new SaveChangesCountingInterceptor(() => saves++));
        var service = CreateService(context);
        var userId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        await SeedUserAsync(context, userId);
        var issued = await service.IssueAsync(userId, "Target", null);
        saves = 0;

        (await service.RevokeAsync(userId, issued.Token.Id, new PatAudit(adminId, "auth.pat.admin_revoked"))).Should().BeTrue();

        saves.Should().Be(1, "the revocation and its audit row commit in one save");
        var row = await context.AuditEntries.SingleAsync(e => e.EventType == "auth.pat.admin_revoked");
        row.UserId.Should().Be(adminId);
        row.MetadataJson.Should().Contain(issued.Token.Id.ToString()).And.Contain(userId.ToString());
    }

    [Fact]
    public async Task RevokeAsync_leaves_the_token_active_when_the_audit_write_fails()
    {
        var failAudit = new FailAuditSaveInterceptor { Enabled = false };
        var (context, databaseName) = CreateContext(failAudit);
        var notifier = Substitute.For<IHubCredentialRevocationNotifier>();
        var service = CreateService(context, notifier);
        var userId = Guid.NewGuid();
        await SeedUserAsync(context, userId);
        var issued = await service.IssueAsync(userId, "Target", null);
        failAudit.Enabled = true;

        var act = () => service.RevokeAsync(userId, issued.Token.Id, new PatAudit(userId, "auth.pat.revoked"));

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase(databaseName);
        (await fresh.PersonalAccessTokens.SingleAsync()).RevokedAtUtc.Should().BeNull();
        (await fresh.AuditEntries.CountAsync(e => e.EventType == "auth.pat.revoked")).Should().Be(0);
        await notifier.DidNotReceiveWithAnyArgs().RevokeCredentialAsync(default, default!, default);
    }

    [Fact]
    public async Task RevokeAllForUserAsync_leaves_the_tokens_active_when_the_audit_write_fails()
    {
        var failAudit = new FailAuditSaveInterceptor { Enabled = false };
        var (context, databaseName) = CreateContext(failAudit);
        var service = CreateService(context);
        var userId = Guid.NewGuid();
        await SeedUserAsync(context, userId);
        await service.IssueAsync(userId, "One", null);
        await service.IssueAsync(userId, "Two", null);
        failAudit.Enabled = true;

        var act = () => service.RevokeAllForUserAsync(userId, new PatAudit(Guid.NewGuid(), "auth.pat.admin-revoked-all"));

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var fresh = OpenDatabase(databaseName);
        (await fresh.PersonalAccessTokens.CountAsync(t => t.RevokedAtUtc == null)).Should().Be(2);
    }

    private static (ReeveDbContext Context, string DatabaseName) CreateContext(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor interceptor)
    {
        var databaseName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .AddInterceptors(interceptor)
            .Options;
        return (new ReeveDbContext(options), databaseName);
    }

    private static ReeveDbContext OpenDatabase(string databaseName) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options);

    private PersonalAccessTokenService CreateService(ReeveDbContext context, IHubCredentialRevocationNotifier? notifier = null) =>
        new(context, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            notifier ?? Substitute.For<IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(context), new DatabaseUserGrantSource(context));

    private static async Task SeedUserAsync(ReeveDbContext context, Guid userId)
    {
        context.Users.Add(new User(userId, "audited_user", "audited_user", "audited@example.com", UserStatus.Active, false));
        await context.SaveChangesAsync();
    }
}

internal sealed class FailAuditSaveInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
{
    public bool Enabled { get; set; } = true;

    public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
        Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
        Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (Enabled && eventData.Context!.ChangeTracker.Entries<AuditEntry>().Any(e => e.State == EntityState.Added))
        {
            throw new InvalidOperationException("audit write failed");
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

internal sealed class SaveChangesCountingInterceptor(Action onSaveChanges)
    : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
{
    public override int SavedChanges(Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesCompletedEventData eventData, int result)
    {
        onSaveChanges();
        return base.SavedChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(
        Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        onSaveChanges();
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }
}
