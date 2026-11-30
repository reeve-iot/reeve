using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Reeve.Api.RateLimiting;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests.Authentication;

public sealed class PatAwarePartitionKeysTests
{
    private static HttpContext BuildContextWithPat(Guid tokenId, Guid userId)
    {
        var context = new DefaultHttpContext();
        var claims = new[]
        {
            new Claim(PatScopeClaims.TokenIdClaim, tokenId.ToString()),
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
        };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Pat"));
        return context;
    }

    private static HttpContext BuildContextWithCookieSession(Guid userId)
    {
        var context = new DefaultHttpContext();
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookie"));
        return context;
    }

    private static HttpContext BuildAnonymousContext()
    {
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity());
        return context;
    }

    [Fact]
    public void Resolve_pat_auth_returns_pat_token_id_partition()
    {
        var tokenId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var context = BuildContextWithPat(tokenId, userId);

        var key = PatAwarePartitionKeys.Resolve(context);

        key.Should().Be($"pat:{tokenId}");
    }

    [Fact]
    public void Resolve_two_requests_same_pat_share_bucket()
    {
        var tokenId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var key1 = PatAwarePartitionKeys.Resolve(BuildContextWithPat(tokenId, userId));
        var key2 = PatAwarePartitionKeys.Resolve(BuildContextWithPat(tokenId, userId));

        key1.Should().Be(key2, "same PAT token id → same rate-limit bucket");
    }

    [Fact]
    public void Resolve_two_different_pats_same_user_get_separate_buckets()
    {
        var tokenId1 = Guid.NewGuid();
        var tokenId2 = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var key1 = PatAwarePartitionKeys.Resolve(BuildContextWithPat(tokenId1, userId));
        var key2 = PatAwarePartitionKeys.Resolve(BuildContextWithPat(tokenId2, userId));

        key1.Should().NotBe(key2, "different PAT token ids → separate rate-limit buckets");
        key1.Should().StartWith("pat:");
        key2.Should().StartWith("pat:");
    }

    [Fact]
    public void Resolve_cookie_session_returns_user_id_partition()
    {
        var userId = Guid.NewGuid();
        var context = BuildContextWithCookieSession(userId);

        var key = PatAwarePartitionKeys.Resolve(context);

        key.Should().Be($"user:{userId}");
    }

    [Fact]
    public void Resolve_cookie_session_not_affected_by_pat_partition()
    {
        var userId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();

        var patKey = PatAwarePartitionKeys.Resolve(BuildContextWithPat(tokenId, userId));
        var cookieKey = PatAwarePartitionKeys.Resolve(BuildContextWithCookieSession(userId));

        patKey.Should().StartWith("pat:");
        cookieKey.Should().StartWith("user:");
        patKey.Should().NotBe(cookieKey, "PAT and cookie-session requests must not share a bucket");
    }

    [Fact]
    public void Resolve_anonymous_returns_anon()
    {
        var key = PatAwarePartitionKeys.Resolve(BuildAnonymousContext());
        key.Should().Be("anon");
    }
}
