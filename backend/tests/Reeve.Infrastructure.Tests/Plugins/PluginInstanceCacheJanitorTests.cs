using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceCacheJanitorTests
{
    [Fact]
    public async Task Forgetting_an_instance_deletes_the_keys_of_its_namespace_found_on_the_primary()
    {
        var instanceId = Guid.NewGuid();
        var prefix = $"plugin:{instanceId:D}:";
        var db = Substitute.For<IDatabase>();
        var deleted = new List<string>();
        db.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci => { lock (deleted) deleted.Add(((RedisKey)ci[0]).ToString()); return Task.FromResult(true); });
        var primary = Server(isReplica: false, prefix + "a", prefix + "b");
        var replica = Server(isReplica: true, prefix + "a");
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
        redis.GetServers().Returns([primary, replica]);
        var janitor = new PluginInstanceCacheJanitor(redis, NullLogger<PluginInstanceCacheJanitor>.Instance);

        await janitor.ForgetInstanceAsync(instanceId, CancellationToken.None);

        deleted.Should().BeEquivalentTo(prefix + "a", prefix + "b");
        primary.Received().KeysAsync(Arg.Any<int>(), (RedisValue)(prefix + "*"), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>());
        replica.DidNotReceiveWithAnyArgs().KeysAsync();
    }

    [Fact]
    public async Task A_redis_fault_while_forgetting_does_not_fail_the_delete()
    {
        var server = Substitute.For<IServer>();
        server.IsConnected.Returns(true);
        server.KeysAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(_ => throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "down", null, CommandStatus.Unknown));
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetServers().Returns([server]);
        var janitor = new PluginInstanceCacheJanitor(redis, NullLogger<PluginInstanceCacheJanitor>.Instance);

        var forget = () => janitor.ForgetInstanceAsync(Guid.NewGuid(), CancellationToken.None);

        await forget.Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_unconnected_primary_is_skipped_with_a_warning()
    {
        var offline = Server(isReplica: false, "plugin:x:a");
        offline.IsConnected.Returns(false);
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(Substitute.For<IDatabase>());
        redis.GetServers().Returns([offline]);
        var logger = new WarningLogger();
        var janitor = new PluginInstanceCacheJanitor(redis, logger);

        await janitor.ForgetInstanceAsync(Guid.NewGuid(), CancellationToken.None);

        offline.DidNotReceiveWithAnyArgs().KeysAsync();
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("not connected");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task Only_keys_past_the_limit_are_reported_as_left_behind(int pastLimit, bool warned)
    {
        var instanceId = Guid.NewGuid();
        var prefix = $"plugin:{instanceId:D}:";
        var keys = Enumerable.Range(0, PluginInstanceCacheJanitor.MaxKeysPerInstance + pastLimit).Select(i => prefix + i).ToArray();
        var db = Substitute.For<IDatabase>();
        db.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(true));
        var primary = Server(isReplica: false, keys);
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
        redis.GetServers().Returns([primary]);
        var logger = new WarningLogger();
        var janitor = new PluginInstanceCacheJanitor(redis, logger);

        await janitor.ForgetInstanceAsync(instanceId, CancellationToken.None);

        db.ReceivedCalls().Count().Should().Be(PluginInstanceCacheJanitor.MaxKeysPerInstance);
        logger.Warnings.Any(w => w.Contains("left more than")).Should().Be(warned);
    }

    private sealed class WarningLogger : ILogger<PluginInstanceCacheJanitor>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private static IServer Server(bool isReplica, params string[] keys)
    {
        var server = Substitute.For<IServer>();
        server.IsConnected.Returns(true);
        server.IsReplica.Returns(isReplica);
        server.KeysAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(_ => Enumerate(keys));
        return server;
    }

    private static async IAsyncEnumerable<RedisKey> Enumerate(string[] keys)
    {
        await Task.Yield();
        foreach (var key in keys)
        {
            yield return key;
        }
    }
}
