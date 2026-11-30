using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.ConfigFlow;

[Collection("RedisIntegration")]
public sealed class ConfigFlowReconciliationSlotScanTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private IConnectionMultiplexer redis = null!;

    public async ValueTask InitializeAsync() => redis = await redisFixture.ConnectAsync();

    public ValueTask DisposeAsync()
    {
        redis.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_user_holding_only_a_stale_slot_has_it_reaped()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => now);
        var store = new RedisConfigFlowStore(
            redis, Options.Create(new ConfigFlowOptions()), clock, NullLogger<RedisConfigFlowStore>.Instance);
        var userId = Guid.NewGuid();
        var flowId = "flow-" + Guid.NewGuid().ToString("N");

        (await store.TryReserveUserFlowSlotAsync(userId, flowId, 5, CancellationToken.None)).Should().BeTrue();
        (await redis.GetDatabase().KeyExistsAsync(RedisConfigFlowStore.UserFlowSetKey(userId)))
            .Should().BeFalse("a reservation alone writes no flow-index key, which is the whole point here");

        now = now.Add(TimeSpan.FromMinutes(5));

        var service = new ConfigFlowReconciliationJob(
            store,
            redis,
            Options.Create(new ConfigFlowOptions()),
            Substitute.For<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<ConfigFlowReconciliationJob>.Instance);
        await service.ReconcileAsync(CancellationToken.None);

        (await store.GetUserFlowCountAsync(userId, CancellationToken.None)).Should().Be(0,
            "the pass must reach a slot-only user and reap the slot whose flow key is gone");
    }
}
