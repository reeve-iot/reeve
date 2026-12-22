using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.Hubs;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Hubs;

[Collection("IntegrationTests")]
public sealed class HubCredentialStateSourceTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task Mixed_authority_states_keep_live_session_pat_and_enabled_user_only()
    {
        await factory.ResetDatabaseAsync();
        var activeUser = await factory.CreateUserAsync($"hub-state-active-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var anotherActiveUser = await factory.CreateUserAsync($"hub-state-other-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var disabledUser = await factory.CreateUserAsync($"hub-state-disabled-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var deletedUser = await factory.CreateUserAsync($"hub-state-deleted-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var livePatId = Guid.NewGuid();
        var expiredPatId = Guid.NewGuid();
        var revokedPatId = Guid.NewGuid();
        var disabledPatId = Guid.NewGuid();
        var deletedPatId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            db.Users.Single(x => x.Id == disabledUser).SetStatus(UserStatus.Disabled);
            var revokedToken = PersonalAccessToken.Create(revokedPatId, activeUser, "revoked", new string('c', 64), "12345678", now, null);
            revokedToken.Revoke(now);
            db.PersonalAccessTokens.AddRange(
                PersonalAccessToken.Create(livePatId, activeUser, "live", new string('a', 64), "12345678", now, null),
                PersonalAccessToken.Create(expiredPatId, activeUser, "expired", new string('b', 64), "12345678", now.AddDays(-2), now.AddDays(-1)),
                revokedToken,
                PersonalAccessToken.Create(disabledPatId, disabledUser, "disabled-user", new string('d', 64), "12345678", now, null),
                PersonalAccessToken.Create(deletedPatId, deletedUser, "deleted-user", new string('e', 64), "12345678", now, null));
            db.Users.Remove(db.Users.Single(x => x.Id == deletedUser));
            db.UserSessions.AddRange(
                Session("live", activeUser, now.AddHours(1)),
                Session("expired", activeUser, now.AddMinutes(-1)),
                Session("disabled", disabledUser, now.AddHours(1)));
            await db.SaveChangesAsync();
        }

        using var checkScope = factory.Services.CreateScope();
        var source = checkScope.ServiceProvider.GetRequiredService<IHubCredentialStateSource>();
        var connections = new Dictionary<string, HubCredential>
        {
            ["live-session"] = new(activeUser, HubCredentialKind.Session, SessionCredentialFingerprint.Create("live")),
            ["expired-session"] = new(activeUser, HubCredentialKind.Session, SessionCredentialFingerprint.Create("expired")),
            ["disabled-user-session"] = new(disabledUser, HubCredentialKind.Session, SessionCredentialFingerprint.Create("disabled")),
            ["session-user-mismatch"] = new(anotherActiveUser, HubCredentialKind.Session, SessionCredentialFingerprint.Create("live")),
            ["missing-session"] = new(activeUser, HubCredentialKind.Session, SessionCredentialFingerprint.Create("absent")),
            ["live-pat"] = new(activeUser, HubCredentialKind.PersonalAccessToken, livePatId.ToString()),
            ["expired-pat"] = new(activeUser, HubCredentialKind.PersonalAccessToken, expiredPatId.ToString()),
            ["revoked-pat"] = new(activeUser, HubCredentialKind.PersonalAccessToken, revokedPatId.ToString()),
            ["disabled-user"] = new(disabledUser, HubCredentialKind.PersonalAccessToken, disabledPatId.ToString()),
            ["deleted-user"] = new(deletedUser, HubCredentialKind.PersonalAccessToken, deletedPatId.ToString()),
        };
        var aborted = new HashSet<string>(StringComparer.Ordinal);
        var registry = new CredentialConnectionRegistry();
        foreach (var (connectionId, credential) in connections)
            registry.Add(connectionId, credential, () => aborted.Add(connectionId));
        var revalidator = new HubCredentialRevalidationService(registry, source, NullLogger<HubCredentialRevalidationService>.Instance);
        await revalidator.RunTickAsync();

        aborted.Should().BeEquivalentTo("expired-pat", "revoked-pat", "disabled-user", "deleted-user", "session-user-mismatch", "missing-session",
            "expired-session", "disabled-user-session");
    }

    [Fact]
    public async Task A_deleted_session_row_closes_its_socket_at_the_next_check_and_spares_the_users_other_session()
    {
        await factory.ResetDatabaseAsync();
        var user = await factory.CreateUserAsync($"hub-session-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var expiresAt = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow.AddHours(1);
        db.UserSessions.AddRange(Session("signed-out", user, expiresAt), Session("kept", user, expiresAt));
        await db.SaveChangesAsync();
        var closed = new List<string>();
        var registry = new CredentialConnectionRegistry();
        foreach (var session in new[] { "signed-out", "kept" })
            registry.Add(session, new HubCredential(user, HubCredentialKind.Session, SessionCredentialFingerprint.Create(session)), () => closed.Add(session));
        var revalidator = new HubCredentialRevalidationService(registry,
            scope.ServiceProvider.GetRequiredService<IHubCredentialStateSource>(), NullLogger<HubCredentialRevalidationService>.Instance);

        await revalidator.RunTickAsync();
        closed.Should().BeEmpty();

        var key = SessionCredentialFingerprint.Create("signed-out");
        await db.UserSessions.Where(session => session.Key == key).ExecuteDeleteAsync();
        await revalidator.RunTickAsync();

        closed.Should().Equal("signed-out");
    }

    private static UserSession Session(string id, Guid userId, DateTimeOffset expiresAt) => new()
    {
        Key = SessionCredentialFingerprint.Create(id),
        UserId = userId,
        UserName = "state-user",
        CreatedAt = expiresAt.AddHours(-2),
        ExpiresAt = expiresAt,
    };

    [Fact]
    public async Task Production_host_tracks_and_removes_authenticated_hub_connections()
    {
        var previousUserId = TestAuthHandler.UserId;
        var userId = await factory.CreateUserAsync($"hub-filter-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;
        try
        {
            using var client = factory.CreateClient();
            var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest("hub-filter", null));
            createResponse.EnsureSuccessStatusCode();
            var issued = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
            issued.Should().NotBeNull();

            var connection = new HubConnectionBuilder()
                .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options =>
                {
                    options.AccessTokenProvider = () => Task.FromResult<string?>(issued!.Token);
                    options.UseTestServer(factory.Server);
                })
                .Build();

            var registry = factory.Services.GetRequiredService<CredentialConnectionRegistry>();
            string? connectionId = null;
            try
            {
                await connection.StartAsync();
                connectionId = connection.ConnectionId;

                (await WaitForAsync(() => registry.Snapshot().Any(entry => entry.ConnectionId == connectionId),
                    TimeSpan.FromSeconds(5))).Should().BeTrue("the hub filter records the connection after the handshake");
                var tracked = registry.Snapshot().Single(entry => entry.ConnectionId == connectionId);
                tracked.Credential.Should().Be(new HubCredential(userId, HubCredentialKind.PersonalAccessToken, issued!.Id.ToString()));
            }
            finally
            {
                await connection.DisposeAsync();
            }

            (await WaitForAsync(() => !registry.Snapshot().Any(entry => entry.ConnectionId == connectionId),
                TimeSpan.FromSeconds(5))).Should().BeTrue("the hub filter removes the connection after disconnection");
        }
        finally
        {
            TestAuthHandler.UserId = previousUserId;
        }
    }

    private static async Task<bool> WaitForAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(20);
        }
        return predicate();
    }
}
