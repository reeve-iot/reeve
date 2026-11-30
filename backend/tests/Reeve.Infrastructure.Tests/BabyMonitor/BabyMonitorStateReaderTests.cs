using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorStateReaderTests
{
    [Fact]
    public async Task State_health_lists_camera_reasons_before_motion_stuck()
    {
        var profileId = Guid.NewGuid();
        var raised = new BabyMonitorSignalState(true, DateTimeOffset.UtcNow.AddMinutes(-2), null, DateTimeOffset.UtcNow);
        var rules = new BabyMonitorRules(Guid.NewGuid(), 2, Guid.NewGuid(), new HashSet<string>(), 0,
            TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(2), null);
        var stored = new BabyMonitorStoredState(BabyMonitorStoredState.CurrentSchemaVersion,
            BabyMonitorMachineState.Initial(rules) with { MotionStuck = true }, BabyMonitorStoredState.StreamOrigin, [], Guid.NewGuid())
        {
            Health = new BabyMonitorHealthState(rules.CameraDeviceId, raised, raised),
        };
        var stateKey = BabyMonitorRedisKeys.State(profileId).ToString();
        var redisDb = Substitute.For<IDatabase>();
        redisDb.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(call =>
            Task.FromResult(call.Arg<RedisKey>().ToString() == stateKey ? (RedisValue)BabyMonitorStateJson.Serialize(stored) : RedisValue.Null));
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(redisDb);
        var clock = Substitute.For<IBabyMonitorClock>();
        clock.NowAsync(Arg.Any<CancellationToken>()).Returns(DateTimeOffset.UtcNow);
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=localhost;Database=model-only").Options);

        var response = await new BabyMonitorStateReader(redis, clock, db).ReadAsync(profileId, CancellationToken.None);

        response.Health.Should().Equal(BabyMonitorReasons.CameraOffline, BabyMonitorReasons.NoPicture, BabyMonitorReasons.MotionStuck);
    }
}
