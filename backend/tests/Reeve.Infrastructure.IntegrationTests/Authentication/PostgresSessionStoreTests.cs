using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class PostgresSessionStoreTests : IAsyncLifetime
{
    private static readonly Guid UserId = Guid.NewGuid();

    private readonly SessionReplicas replicas = new($"sessions-{Guid.NewGuid():N}");
    private ReeveDbContext db = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await replicas.CreateDatabaseAsync();
        await db.SeedUserAsync(UserId);
    }

    public async ValueTask DisposeAsync()
    {
        await db.DisposeAsync();
        await replicas.DisposeAsync();
    }

    [Fact]
    public async Task A_session_made_by_one_replica_is_read_by_another()
    {
        var providerId = Guid.NewGuid();
        var sessionId = await replicas.Add().Store.CreateSessionAsync(UserId, SessionReplicas.UserFor(UserId), providerId, cancellationToken: Token);

        var session = await replicas.Add().Store.GetSessionAsync(sessionId, Token);

        session.Should().Be(new StoredSession(
            UserId, SessionReplicas.UserName, replicas.Clock.GetUtcNow(), replicas.Clock.GetUtcNow() + SessionReplicas.Lifetime, providerId));
    }

    [Fact]
    public async Task The_stored_row_shows_neither_the_cookie_value_nor_the_refresh_token()
    {
        var sessionId = await replicas.Add().Store.CreateSessionAsync(
            UserId, SessionReplicas.UserFor(UserId), Guid.NewGuid(), "idp-refresh-token", replicas.Clock.GetUtcNow(), Token);

        var row = await db.UserSessions.AsNoTracking().SingleAsync(Token);

        row.Key.Should().Be(SessionKeys.Of(sessionId)).And.NotContain(sessionId);
        row.IdpRefreshTokenProtected.Should().NotContain("idp-refresh-token");
        new SessionTokenProtector(TestDbContextFactory.DataProtectionProvider).Unprotect(row.IdpRefreshTokenProtected!)
            .Should().Be("idp-refresh-token");
    }

    [Fact]
    public async Task A_fresh_copy_answers_until_its_thirty_seconds_are_over()
    {
        var replica = replicas.Add();
        var sessionId = await SignInAsync(replica);
        await replica.Store.GetSessionAsync(sessionId, Token);
        await db.UserSessions.ExecuteDeleteAsync(Token);

        replicas.Clock.Advance(PostgresSessionStore.FreshFor - TimeSpan.FromSeconds(1));
        (await replica.Store.GetSessionAsync(sessionId, Token)).Should().NotBeNull();

        replicas.Clock.Advance(TimeSpan.FromSeconds(1));
        (await replica.Store.GetSessionAsync(sessionId, Token)).Should().BeNull();
    }

    [Fact]
    public async Task A_sign_out_reaches_another_replica_with_the_revocation_message()
    {
        var first = replicas.Add();
        var second = replicas.Add();
        var sessionId = await SignInAsync(first);
        await first.Store.GetSessionAsync(sessionId, Token);
        await second.Store.GetSessionAsync(sessionId, Token);

        await first.Store.DeleteSessionAsync(sessionId, UserId, Token);

        (await first.Store.GetSessionAsync(sessionId, Token)).Should().BeNull();
        (await second.Store.GetSessionAsync(sessionId, Token)).Should().NotBeNull("the message has not arrived yet");
        await SessionReplicas.DeliverRevocationsAsync(first, second);
        (await second.Store.GetSessionAsync(sessionId, Token)).Should().BeNull();
    }

    [Fact]
    public async Task A_sign_out_everywhere_ends_every_session_of_that_user_on_every_replica_and_no_other()
    {
        var otherUserId = Guid.NewGuid();
        await db.SeedUserAsync(otherUserId);
        var first = replicas.Add();
        var second = replicas.Add();
        string[] ended = [await SignInAsync(first), await SignInAsync(second)];
        var kept = await first.Store.CreateSessionAsync(otherUserId, SessionReplicas.UserFor(otherUserId), cancellationToken: Token);
        foreach (var sessionId in ended.Append(kept))
        {
            await first.Store.GetSessionAsync(sessionId, Token);
            await second.Store.GetSessionAsync(sessionId, Token);
        }

        await first.Store.DeleteAllUserSessionsAsync(UserId, Token);
        await SessionReplicas.DeliverRevocationsAsync(first, second);

        foreach (var replica in new[] { first, second })
        {
            (await replica.Store.GetSessionAsync(ended[0], Token)).Should().BeNull();
            (await replica.Store.GetSessionAsync(ended[1], Token)).Should().BeNull();
            (await replica.Store.GetSessionAsync(kept, Token)).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task A_batch_of_revoked_fingerprints_drops_each_of_their_copies()
    {
        var replica = replicas.Add();
        string[] sessionIds = [await SignInAsync(replica), await SignInAsync(replica)];
        foreach (var sessionId in sessionIds)
        {
            await replica.Store.GetSessionAsync(sessionId, Token);
        }

        await replica.Bus.DeliverAsync(
            ClusterChannels.HubCredentialRevoked, HubRevocationHint.ForCredentials(HubCredentialKind.Session, sessionIds));

        replica.Store.CopyCount.Should().Be(0);
    }

    [Fact]
    public async Task A_copy_is_served_while_the_database_is_away_and_for_fifteen_minutes_at_most()
    {
        var replica = replicas.Add();
        var sessionId = await SignInAsync(replica);
        await replica.Store.GetSessionAsync(sessionId, Token);
        replica.DatabaseIsAway = true;

        replicas.Clock.Advance(PostgresSessionStore.KeptFor - TimeSpan.FromSeconds(1));
        (await replica.Store.GetSessionAsync(sessionId, Token))!.UserId.Should().Be(UserId);

        replicas.Clock.Advance(TimeSpan.FromSeconds(1));
        var read = () => replica.Store.GetSessionAsync(sessionId, Token);
        (await read.Should().ThrowAsync<Exception>()).Which.Should().Match<Exception>(thrown => DatabaseContention.IsDatabaseOutage(thrown));
    }

    [Fact]
    public async Task A_database_that_hangs_holds_up_a_session_with_a_copy_for_a_few_seconds_only()
    {
        var replica = replicas.Add();
        var sessionId = await SignInAsync(replica);
        await replica.Store.GetSessionAsync(sessionId, Token);
        replicas.Clock.Advance(PostgresSessionStore.FreshFor);
        await using var held = await db.Database.BeginTransactionAsync(Token);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE auth.user_sessions IN ACCESS EXCLUSIVE MODE", Token);

        var session = await replica.Store.GetSessionAsync(sessionId, Token).WaitAsync(PostgresSessionStore.WaitWithCopy * 3, Token);

        session!.UserId.Should().Be(UserId);
    }

    [Fact]
    public async Task A_database_that_accepts_no_connection_holds_up_a_session_with_a_copy_for_a_few_seconds_only()
    {
        var replica = replicas.Add();
        var sessionId = await SignInAsync(replica);
        await replica.Store.GetSessionAsync(sessionId, Token);
        replicas.Clock.Advance(PostgresSessionStore.FreshFor);
        using var silence = replica.SilenceDatabase();

        var session = await replica.Store.GetSessionAsync(sessionId, Token).WaitAsync(PostgresSessionStore.WaitWithCopy * 3, Token);

        session!.UserId.Should().Be(UserId);
    }

    [Fact]
    public async Task A_caller_that_gives_up_early_leaves_the_copy_ready_for_the_next_one()
    {
        var replica = replicas.Add();
        var sessionId = await SignInAsync(replica);
        await replica.Store.GetSessionAsync(sessionId, Token);
        replicas.Clock.Advance(PostgresSessionStore.FreshFor);
        using var silence = replica.SilenceDatabase();
        using var impatient = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var abandoned = () => replica.Store.GetSessionAsync(sessionId, impatient.Token);
        await abandoned.Should().ThrowAsync<OperationCanceledException>();
        await Task.Delay(PostgresSessionStore.WaitWithCopy + TimeSpan.FromSeconds(2), Token);
        var askedBefore = replica.ScopesOpened;

        (await replica.Store.GetSessionAsync(sessionId, Token))!.UserId.Should().Be(UserId);

        replica.ScopesOpened.Should().Be(askedBefore);
    }

    [Fact]
    public async Task A_database_that_is_away_is_asked_again_after_thirty_seconds_and_not_by_every_request()
    {
        var replica = replicas.Add();
        var sessionId = await SignInAsync(replica);
        await replica.Store.GetSessionAsync(sessionId, Token);
        replica.DatabaseIsAway = true;
        replicas.Clock.Advance(PostgresSessionStore.FreshFor);
        await replica.Store.GetSessionAsync(sessionId, Token);
        var askedBefore = replica.ScopesOpened;

        await replica.Store.GetSessionAsync(sessionId, Token);
        replica.ScopesOpened.Should().Be(askedBefore);

        replicas.Clock.Advance(PostgresSessionStore.FreshFor);
        await replica.Store.GetSessionAsync(sessionId, Token);
        replica.ScopesOpened.Should().Be(askedBefore + 1);
    }

    [Fact]
    public async Task A_database_that_is_away_without_a_copy_fails_the_read_instead_of_denying_the_session()
    {
        var sessionId = await SignInAsync(replicas.Add());
        var replica = replicas.Add();
        replica.DatabaseIsAway = true;

        var read = () => replica.Store.GetSessionAsync(sessionId, Token);

        (await read.Should().ThrowAsync<Exception>()).Which.Should().Match<Exception>(thrown => DatabaseContention.IsDatabaseOutage(thrown));
    }

    [Fact]
    public async Task A_session_whose_user_was_disabled_is_gone_from_the_database()
    {
        var replica = replicas.Add();
        var sessionId = await SignInAsync(replica);
        await db.Users.Where(user => user.Id == UserId)
            .ExecuteUpdateAsync(user => user.SetProperty(entity => entity.Status, UserStatus.Disabled), Token);

        (await replica.Store.GetSessionAsync(sessionId, Token)).Should().BeNull();

        (await db.UserSessions.CountAsync(Token)).Should().Be(0);
    }

    [Fact]
    public async Task An_expired_session_is_not_returned_from_the_database_or_from_a_copy()
    {
        var replica = replicas.Add();
        var sessionId = await SignInAsync(replica);
        replicas.Clock.Advance(SessionReplicas.Lifetime - TimeSpan.FromSeconds(1));
        (await replica.Store.GetSessionAsync(sessionId, Token)).Should().NotBeNull();

        replicas.Clock.Advance(TimeSpan.FromSeconds(1));

        (await replica.Store.GetSessionAsync(sessionId, Token)).Should().BeNull();
        (await replicas.Add().Store.GetSessionAsync(sessionId, Token)).Should().BeNull();
        (await replica.Store.SlideSessionAsync(sessionId, Token)).Should().BeFalse();
    }

    [Fact]
    public async Task A_sign_in_deletes_the_expired_rows_and_keeps_the_others()
    {
        var replica = replicas.Add();
        await SignInAsync(replica);
        replicas.Clock.Advance(SessionReplicas.Lifetime / 2);
        var living = await SignInAsync(replica);
        replicas.Clock.Advance(SessionReplicas.Lifetime / 2);

        var created = await SignInAsync(replica);

        (await db.UserSessions.Select(row => row.Key).ToListAsync(Token))
            .Should().BeEquivalentTo(SessionKeys.Of(living), SessionKeys.Of(created));
    }

    [Fact]
    public async Task Copies_nobody_asks_for_any_more_leave_the_memory()
    {
        var replica = replicas.Add();
        await replica.Store.GetSessionAsync(await SignInAsync(replica), Token);
        await replica.Store.GetSessionAsync(await SignInAsync(replica), Token);
        replicas.Clock.Advance(PostgresSessionStore.KeptFor);

        await replica.Store.GetSessionAsync(await SignInAsync(replica), Token);

        replica.Store.CopyCount.Should().Be(1);
    }

    private static Task<string> SignInAsync(SessionReplica replica) =>
        replica.Store.CreateSessionAsync(UserId, SessionReplicas.UserFor(UserId), cancellationToken: Token);
}
