using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("RedisIntegration")]
public sealed class RedisSessionStoreTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan TtlTolerance = TimeSpan.FromMinutes(1);

    private IConnectionMultiplexer multiplexer = null!;

    public async ValueTask InitializeAsync() => multiplexer = await redisFixture.ConnectAsync();

    public ValueTask DisposeAsync()
    {
        multiplexer.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_refresh_restores_the_full_lifetime_on_the_session_and_the_users_session_set()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId));
        var db = multiplexer.GetDatabase();
        await db.KeyExpireAsync(SessionKey(sessionId), TimeSpan.FromMinutes(5));
        await db.KeyExpireAsync(UserSessionsKey(userId), TimeSpan.FromMinutes(5));

        await store.RefreshSessionTtlAsync(sessionId, userId);

        (await db.KeyTimeToLiveAsync(SessionKey(sessionId))).Should().BeCloseTo(Lifetime, TtlTolerance);
        (await db.KeyTimeToLiveAsync(UserSessionsKey(userId))).Should().BeCloseTo(Lifetime, TtlTolerance);
    }

    [Fact]
    public async Task A_refresh_of_a_deleted_session_does_not_bring_it_back()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId));
        await store.DeleteSessionAsync(sessionId, userId);

        await store.RefreshSessionTtlAsync(sessionId, userId);

        (await store.GetSessionAsync(sessionId)).Should().BeNull();
        (await multiplexer.GetDatabase().KeyExistsAsync(SessionKey(sessionId))).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_stored_by_the_previous_writer_still_reads()
    {
        var sessionId = Guid.NewGuid().ToString("N");
        const string storedByPreviousWriter =
            """{"UserId":"6f1c2a8e-3b4d-4e5f-8a9b-0c1d2e3f4a5b","User":{"Id":"6f1c2a8e-3b4d-4e5f-8a9b-0c1d2e3f4a5b","UserName":"oidc-user","DisplayName":"OIDC User","Email":"oidc-user@example.com","MustChangePassword":true,"Roles":["Administrator"],"Permissions":["devices.view","devices.control"],"Features":{"MatterBridge":true}},"CreatedAt":"2026-09-01T08:30:00+02:00","OidcProviderId":"0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d","IdpRefreshToken":"idp-refresh-token","IdpAccessTokenExpiresAt":"2026-09-01T09:30:00+00:00","LastOidcRoleSyncAt":"2026-09-01T09:00:00+00:00"}""";
        await multiplexer.GetDatabase().StringSetAsync(SessionKey(sessionId), storedByPreviousWriter, TimeSpan.FromMinutes(5));

        var session = await CreateStore().GetSessionAsync(sessionId);

        var userId = Guid.Parse("6f1c2a8e-3b4d-4e5f-8a9b-0c1d2e3f4a5b");
        session.Should().BeEquivalentTo(new StoredSession(
            userId,
            new CurrentUserResponse(userId, "oidc-user", "OIDC User", "oidc-user@example.com", true, ["Administrator"], ["devices.view", "devices.control"], new ClientFeatureFlags(MatterBridge: true)),
            new DateTimeOffset(2026, 9, 1, 8, 30, 0, TimeSpan.FromHours(2)),
            Guid.Parse("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"),
            "idp-refresh-token",
            new DateTimeOffset(2026, 9, 1, 9, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task A_session_written_now_is_readable_by_the_previous_reader()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "idp-refresh-token", DateTimeOffset.UtcNow.AddHours(1));

        var raw = await multiplexer.GetDatabase().StringGetAsync(SessionKey(sessionId));
        var readByPreviousReader = JsonSerializer.Deserialize<StoredSession>((string)raw!);

        readByPreviousReader.Should().NotBeNull();
        readByPreviousReader.Should().BeEquivalentTo(await store.GetSessionAsync(sessionId));
    }

    [Fact]
    public async Task A_refresh_write_rewrites_the_session_and_keeps_its_remaining_ttl()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "idp-refresh-token");
        await multiplexer.GetDatabase().KeyExpireAsync(SessionKey(sessionId), TimeSpan.FromHours(2));
        var syncedAt = DateTimeOffset.UtcNow;
        var promoted = UserFor(userId) with { Roles = ["Household Member"], Permissions = ["devices.view"] };

        (await store.WriteIdpRefreshAsync(sessionId, "idp-refresh-token", promoted, "rotated-refresh-token", syncedAt.AddHours(1), syncedAt))
            .Should().BeTrue();

        var session = await store.GetSessionAsync(sessionId);
        session!.User.Should().BeEquivalentTo(promoted);
        session.IdpRefreshToken.Should().Be("rotated-refresh-token");
        session.LastOidcRoleSyncAt.Should().Be(syncedAt);
        (await multiplexer.GetDatabase().KeyTimeToLiveAsync(SessionKey(sessionId))).Should().BeCloseTo(TimeSpan.FromHours(2), TtlTolerance);
    }

    [Fact]
    public async Task A_refresh_write_for_a_token_the_session_no_longer_holds_changes_nothing()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "peer-rotated-token");
        var before = await store.GetSessionAsync(sessionId);

        var written = await store.WriteIdpRefreshAsync(
            sessionId, "spent-token", UserFor(userId) with { Roles = [] }, "stale-result", DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow);

        written.Should().BeFalse();
        (await store.GetSessionAsync(sessionId)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_refresh_write_does_not_resurrect_a_signed_out_session()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "idp-refresh-token");
        await store.DeleteSessionAsync(sessionId, userId);

        var written = await store.WriteIdpRefreshAsync(
            sessionId, "idp-refresh-token", UserFor(userId), "rotated", DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow);

        written.Should().BeFalse();
        (await store.GetSessionAsync(sessionId)).Should().BeNull();
    }

    [Fact]
    public async Task Storing_a_rotated_token_leaves_the_expiry_the_roles_and_the_remaining_ttl_alone()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "spent-token", DateTimeOffset.UtcNow.AddMinutes(-1));
        await multiplexer.GetDatabase().KeyExpireAsync(SessionKey(sessionId), TimeSpan.FromHours(2));
        var before = await store.GetSessionAsync(sessionId);

        (await store.ReplaceIdpRefreshTokenAsync(sessionId, "spent-token", "rotated-token")).Should().BeTrue();

        var session = await store.GetSessionAsync(sessionId);
        session!.IdpRefreshToken.Should().Be("rotated-token");
        session.IdpAccessTokenExpiresAt.Should().Be(before!.IdpAccessTokenExpiresAt);
        session.LastOidcRoleSyncAt.Should().Be(before.LastOidcRoleSyncAt);
        session.User.Should().BeEquivalentTo(before.User);
        (await multiplexer.GetDatabase().KeyTimeToLiveAsync(SessionKey(sessionId))).Should().BeCloseTo(TimeSpan.FromHours(2), TtlTolerance);
    }

    [Fact]
    public async Task Storing_a_rotated_token_is_refused_while_the_session_holds_another_one()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "peer-rotated-token");
        var before = await store.GetSessionAsync(sessionId);

        var stored = await store.ReplaceIdpRefreshTokenAsync(sessionId, "spent-token", "rotated-token");

        stored.Should().BeFalse();
        (await store.GetSessionAsync(sessionId)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Storing_a_rotated_token_does_not_resurrect_a_signed_out_session()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var sessionId = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "spent-token");
        await store.DeleteSessionAsync(sessionId, userId);

        (await store.ReplaceIdpRefreshTokenAsync(sessionId, "spent-token", "rotated-token")).Should().BeFalse();

        (await store.GetSessionAsync(sessionId)).Should().BeNull();
    }

    [Fact]
    public async Task A_conditional_delete_ends_the_session_only_while_it_holds_the_refused_token()
    {
        var store = CreateStore();
        var userId = Guid.NewGuid();
        var kept = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "peer-rotated-token");
        var ended = await store.CreateSessionAsync(userId, UserFor(userId), Guid.NewGuid(), "refused-token");

        (await store.DeleteSessionIfRefreshTokenAsync(kept, "refused-token")).Should().BeFalse();
        (await store.DeleteSessionIfRefreshTokenAsync(ended, "refused-token")).Should().BeTrue();

        (await store.GetSessionAsync(kept)).Should().NotBeNull();
        (await store.GetSessionAsync(ended)).Should().BeNull();
        (await multiplexer.GetDatabase().SetMembersAsync(UserSessionsKey(userId))).Select(member => member.ToString())
            .Should().Equal(kept);
    }

    private RedisSessionStore CreateStore() =>
        new(multiplexer, Options.Create(new RedisOptions { SessionLifetimeDays = (int)Lifetime.TotalDays }), NSubstitute.Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>());

    private static CurrentUserResponse UserFor(Guid userId) =>
        new(userId, "session-user", "Session User", "session-user@example.com", false, ["Administrator"], ["devices.view", "devices.control"]);

    private static string SessionKey(string sessionId) => $"reeve:session:{sessionId}";

    private static string UserSessionsKey(Guid userId) => $"reeve:user:{userId}:sessions";
}
