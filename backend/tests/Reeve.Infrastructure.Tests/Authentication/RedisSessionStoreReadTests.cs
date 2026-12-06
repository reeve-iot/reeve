using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class RedisSessionStoreReadTests
{
    [Fact]
    public async Task Redis_transport_failure_is_thrown_and_not_reported_as_an_unreadable_session()
    {
        var (store, batch) = Build();
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(_ => Task.FromException<RedisValue>(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "Redis is unavailable.", null, CommandStatus.Unknown)));

        var act = () => store.GetSessionReadResultAsync(["session-secret"]);

        await act.Should().ThrowAsync<RedisConnectionException>();
    }

    [Fact]
    public async Task Stored_non_json_value_is_reported_as_unreadable()
    {
        var (store, batch) = Build();
        batch.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult((RedisValue)"not-json"));

        var result = await store.GetSessionReadResultAsync(["session-secret"]);

        result.Sessions.Should().BeEmpty();
        result.UnreadableSessionIds.Should().BeEquivalentTo("session-secret");
    }

    private static (RedisSessionStore Store, IBatch Batch) Build()
    {
        var batch = Substitute.For<IBatch>();
        var database = Substitute.For<IDatabase>();
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetDatabase().ReturnsForAnyArgs(database);
        database.CreateBatch().Returns(batch);
        return (new RedisSessionStore(multiplexer, Options.Create(new RedisOptions()),
            Substitute.For<IHubCredentialRevocationNotifier>()), batch);
    }
}
