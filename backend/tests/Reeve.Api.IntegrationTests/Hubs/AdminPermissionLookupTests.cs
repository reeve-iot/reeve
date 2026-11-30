using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Hubs;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Hubs;

[Collection("IntegrationTests")]
public sealed class AdminPermissionLookupTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_token_is_live_only_while_it_exists_is_not_revoked_and_has_not_expired()
    {
        await factory.ResetDatabaseAsync();
        var owner = await factory.CreateUserAsync($"lookup-owner-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var live = Guid.NewGuid();
        var openEnded = Guid.NewGuid();
        var revoked = Guid.NewGuid();
        var expired = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
        var revokedToken = PersonalAccessToken.Create(revoked, owner, "revoked", new string('c', 64), "12345678", now.AddDays(-1), null);
        revokedToken.Revoke(now.AddHours(-1));
        db.PersonalAccessTokens.AddRange(
            PersonalAccessToken.Create(live, owner, "live", new string('a', 64), "12345678", now.AddDays(-1), now.AddDays(1)),
            PersonalAccessToken.Create(openEnded, owner, "open-ended", new string('b', 64), "12345678", now.AddDays(-1), null),
            revokedToken,
            PersonalAccessToken.Create(expired, owner, "expired", new string('d', 64), "12345678", now.AddDays(-2), now.AddHours(-1)));
        await db.SaveChangesAsync();
        var lookup = new DatabaseAdminPermissionLookup(db, scope.ServiceProvider.GetRequiredService<TimeProvider>());

        (await lookup.IsTokenLiveAsync(live, CancellationToken.None)).Should().BeTrue();
        (await lookup.IsTokenLiveAsync(openEnded, CancellationToken.None)).Should().BeTrue();
        (await lookup.IsTokenLiveAsync(revoked, CancellationToken.None)).Should().BeFalse();
        (await lookup.IsTokenLiveAsync(expired, CancellationToken.None)).Should().BeFalse();
        (await lookup.IsTokenLiveAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_user_who_is_not_active_holds_no_realtime_permission_whatever_their_roles()
    {
        await factory.ResetDatabaseAsync();
        var active = await factory.CreateUserAsync($"lookup-active-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var disabled = await factory.CreateUserAsync($"lookup-disabled-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.Users.Single(user => user.Id == disabled).SetStatus(UserStatus.Disabled);
        await db.SaveChangesAsync();
        var lookup = new DatabaseAdminPermissionLookup(db, scope.ServiceProvider.GetRequiredService<TimeProvider>());

        (await lookup.GetHeldCodesAsync(active, CancellationToken.None)).Should().NotBeEmpty();
        (await lookup.GetHeldCodesAsync(disabled, CancellationToken.None)).Should().BeEmpty();
    }
}
