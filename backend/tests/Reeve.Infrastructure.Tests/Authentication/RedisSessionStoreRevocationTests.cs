using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class RedisSessionStoreRevocationTests
{
    [Fact]
    public async Task Conditional_OIDC_termination_publishes_session_hint_after_redis_commit()
    {
        var (store, database, transaction, notifier, sessionId, userId) = Build();
        database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(SessionValue(userId, "spent-token"));
        var committed = false;
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(_ => { committed = true; return Task.FromResult(true); });
        notifier.RevokeCredentialAsync(Arg.Any<HubCredentialKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                committed.Should().BeTrue();
                call.ArgAt<HubCredentialKind>(0).Should().Be(HubCredentialKind.Session);
                call.ArgAt<string>(1).Should().Be(sessionId);
                return Task.CompletedTask;
            });

        var deleted = await store.DeleteSessionIfRefreshTokenAsync(sessionId, "spent-token");

        deleted.Should().BeTrue();
        await notifier.Received(1).RevokeCredentialAsync(HubCredentialKind.Session, sessionId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Conditional_OIDC_termination_does_not_publish_when_redis_commit_fails()
    {
        var (store, database, transaction, notifier, _, userId) = Build();
        database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(SessionValue(userId, "spent-token"));
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(Task.FromResult(false));

        var deleted = await store.DeleteSessionIfRefreshTokenAsync("session-failed", "spent-token");

        deleted.Should().BeFalse();
        await notifier.DidNotReceive().RevokeCredentialAsync(Arg.Any<HubCredentialKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refresh_token_rotation_does_not_revoke_the_session()
    {
        var (store, database, transaction, notifier, _, userId) = Build();
        database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(SessionValue(userId, "spent-token"));
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(Task.FromResult(true));

        (await store.ReplaceIdpRefreshTokenAsync("session-rotate", "spent-token", "next-token")).Should().BeTrue();

        await notifier.DidNotReceive().RevokeCredentialAsync(Arg.Any<HubCredentialKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Session_logout_publishes_only_after_delete_commit()
    {
        var (store, _, transaction, notifier, sessionId, userId) = Build();
        var committed = false;
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(_ => { committed = true; return Task.FromResult(true); });
        notifier.RevokeCredentialAsync(Arg.Any<HubCredentialKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => { committed.Should().BeTrue(); return Task.CompletedTask; });

        await store.DeleteSessionAsync(sessionId, userId);

        await notifier.Received(1).RevokeCredentialAsync(HubCredentialKind.Session, sessionId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Session_logout_does_not_publish_when_the_redis_transaction_fails()
    {
        var (store, _, transaction, notifier, sessionId, userId) = Build();
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(Task.FromResult(false));

        await store.DeleteSessionAsync(sessionId, userId);

        await notifier.DidNotReceive().RevokeCredentialAsync(Arg.Any<HubCredentialKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_all_sessions_publishes_one_batch_after_commit()
    {
        var (store, database, transaction, notifier, _, userId) = Build();
        database.SetMembersAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(new RedisValue[] { "session-a", "session-b" }));
        var committed = false;
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(_ => { committed = true; return Task.FromResult(true); });
        notifier.RevokeCredentialsAsync(Arg.Any<HubCredentialKind>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => { committed.Should().BeTrue(); return Task.CompletedTask; });

        await store.DeleteAllUserSessionsAsync(userId);

        await notifier.Received(1).RevokeCredentialsAsync(HubCredentialKind.Session,
            Arg.Is<IReadOnlyCollection<string>>(ids => ids.ToHashSet().SetEquals(new[] { "session-a", "session-b" })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Logout_all_does_not_publish_when_the_redis_transaction_fails()
    {
        var (store, database, transaction, notifier, _, userId) = Build();
        database.SetMembersAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(new RedisValue[] { "session-a" }));
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(Task.FromResult(false));

        await store.DeleteAllUserSessionsAsync(userId);

        await notifier.DidNotReceive().RevokeCredentialsAsync(Arg.Any<HubCredentialKind>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    private static (RedisSessionStore Store, IDatabase Database, ITransaction Transaction, IHubCredentialRevocationNotifier Notifier, string SessionId, Guid UserId) Build()
    {
        var database = Substitute.For<IDatabase>();
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var transaction = Substitute.For<ITransaction>();
        var notifier = Substitute.For<IHubCredentialRevocationNotifier>();
        multiplexer.GetDatabase().ReturnsForAnyArgs(database);
        database.CreateTransaction(Arg.Any<object?>()).Returns(transaction);
        transaction.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(true));
        transaction.SetRemoveAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(true));
        return (new RedisSessionStore(multiplexer, Options.Create(new RedisOptions()), notifier), database, transaction, notifier, "session-oidc", Guid.NewGuid());
    }

    private static RedisValue SessionValue(Guid userId, string refreshToken)
    {
        var session = new StoredSession(userId, null!, DateTimeOffset.UtcNow, Guid.NewGuid(), refreshToken);
        return JsonSerializer.SerializeToUtf8Bytes(session, SessionJsonContext.Default.StoredSession);
    }
}
