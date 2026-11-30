using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
        using var sessionScope = factory.Services.CreateScope();
        var sessionStore = sessionScope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = await sessionStore.CreateSessionAsync(activeUser,
            new CurrentUserResponse(activeUser, "state-user", "State User", null, false, [], []));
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
            await db.SaveChangesAsync();
        }

        using var checkScope = factory.Services.CreateScope();
        var source = checkScope.ServiceProvider.GetRequiredService<IHubCredentialStateSource>();
        var connections = new (string ConnectionId, HubCredential Credential, string? SessionStoreId)[]
        {
            ("live-session", new HubCredential(activeUser, HubCredentialKind.Session, SessionCredentialFingerprint.Create(sessionId)), sessionId),
            ("session-user-mismatch", new HubCredential(anotherActiveUser, HubCredentialKind.Session, SessionCredentialFingerprint.Create(sessionId)), sessionId),
            ("live-pat", new HubCredential(activeUser, HubCredentialKind.PersonalAccessToken, livePatId.ToString()), null),
            ("expired-pat", new HubCredential(activeUser, HubCredentialKind.PersonalAccessToken, expiredPatId.ToString()), null),
            ("revoked-pat", new HubCredential(activeUser, HubCredentialKind.PersonalAccessToken, revokedPatId.ToString()), null),
            ("disabled-user", new HubCredential(disabledUser, HubCredentialKind.PersonalAccessToken, disabledPatId.ToString()), null),
            ("deleted-user", new HubCredential(deletedUser, HubCredentialKind.PersonalAccessToken, deletedPatId.ToString()), null),
            ("missing-session", new HubCredential(activeUser, HubCredentialKind.Session, SessionCredentialFingerprint.Create("absent")), "absent"),
        };
        var aborted = new HashSet<string>(StringComparer.Ordinal);
        var registry = new CredentialConnectionRegistry();
        var connectedAt = checkScope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().Subtract(TimeSpan.FromMinutes(3));
        foreach (var (connectionId, credential, rawSessionId) in connections)
            registry.Add(connectionId, credential, () => aborted.Add(connectionId), connectedAt, rawSessionId);
        var revalidator = new HubCredentialRevalidationService(registry, source,
            Options.Create(new HubCredentialRevalidationOptions { Interval = TimeSpan.FromSeconds(60) }),
            checkScope.ServiceProvider.GetRequiredService<TimeProvider>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevalidationService>.Instance);
        await revalidator.RunTickAsync();

        aborted.Should().BeEquivalentTo("expired-pat", "revoked-pat", "disabled-user", "deleted-user", "session-user-mismatch", "missing-session");
    }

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
