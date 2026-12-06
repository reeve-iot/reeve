using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorMotionReaderRedisFailureTests
{
    public static TheoryData<Exception> RedisFailures => new()
    {
        new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", null, CommandStatus.Unknown),
        new RedisTimeoutException(CommandFlags.None, "slow", CommandStatus.WaitingToBeSent),
        new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "LOADING"),
    };

    [Theory]
    [MemberData(nameof(RedisFailures))]
    public async Task Any_redis_failure_is_absorbed_and_the_read_goes_on_to_the_database(Exception failure)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=unused.invalid").AddInterceptors(new StopAtOpen()).Options));
        await using var provider = services.BuildServiceProvider();
        var gate = Substitute.For<ICameraMotionReader>();
        gate.ReadCountedAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        var reader = new BabyMonitorMotionReader(provider.GetRequiredService<IServiceScopeFactory>(), gate, NullLogger<BabyMonitorMotionReader>.Instance);

        var read = () => reader.ReadAsync([Guid.NewGuid()], CancellationToken.None);

        await read.Should().ThrowAsync<DatabaseReached>();
    }

    private sealed class DatabaseReached : Exception;

    private sealed class StopAtOpen : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken) =>
            throw new DatabaseReached();
    }
}
