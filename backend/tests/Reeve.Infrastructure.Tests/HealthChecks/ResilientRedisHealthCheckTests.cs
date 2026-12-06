using AwesomeAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.HealthChecks;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.HealthChecks;

public sealed class ResilientRedisHealthCheckTests
{
    private static HealthCheckContext MakeContext() =>
        new()
        {
            Registration = new HealthCheckRegistration("redis", Substitute.For<IHealthCheck>(), null, ["degraded"])
        };

    [Fact]
    public async Task CheckHealthAsync_WhenPingSucceeds_ReturnsHealthy()
    {
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        multiplexer.GetDatabase().Returns(db);
        db.PingAsync().Returns(TimeSpan.FromMilliseconds(1));

        var sut = new ResilientRedisHealthCheck(multiplexer);
        var result = await sut.CheckHealthAsync(MakeContext());

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task CheckHealthAsync_FirstFailure_ReturnsDegraded()
    {
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        multiplexer.GetDatabase().Returns(db);
        db.PingAsync().ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "boom", null, CommandStatus.Unknown));

        var sut = new ResilientRedisHealthCheck(multiplexer);
        var result = await sut.CheckHealthAsync(MakeContext());

        result.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    public async Task CheckHealthAsync_SecondFailure_ReturnsDegraded()
    {
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        multiplexer.GetDatabase().Returns(db);
        db.PingAsync().ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "boom", null, CommandStatus.Unknown));

        var sut = new ResilientRedisHealthCheck(multiplexer);
        await sut.CheckHealthAsync(MakeContext());
        var result = await sut.CheckHealthAsync(MakeContext());

        result.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    public async Task CheckHealthAsync_AfterUnhealthyThresholdFailures_ReturnsUnhealthy()
    {
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        multiplexer.GetDatabase().Returns(db);
        db.PingAsync().ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "boom", null, CommandStatus.Unknown));

        var sut = new ResilientRedisHealthCheck(multiplexer);

        HealthCheckResult last = default;
        for (var i = 0; i < ResilientRedisHealthCheck.UnhealthyThreshold; i++)
        {
            last = await sut.CheckHealthAsync(MakeContext());
        }

        last.Status.Should().Be(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task CheckHealthAsync_RecoveryAfterFailures_ResetsCounterAndReturnsHealthy()
    {
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        multiplexer.GetDatabase().Returns(db);

        var failCount = 0;
        db.PingAsync().Returns(_ =>
        {
            if (failCount++ < 2)
                throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "boom", null, CommandStatus.Unknown);
            return Task.FromResult(TimeSpan.FromMilliseconds(1));
        });

        var sut = new ResilientRedisHealthCheck(multiplexer);
        await sut.CheckHealthAsync(MakeContext());
        await sut.CheckHealthAsync(MakeContext());
        var result = await sut.CheckHealthAsync(MakeContext());

        result.Status.Should().Be(HealthStatus.Healthy);
    }
}
