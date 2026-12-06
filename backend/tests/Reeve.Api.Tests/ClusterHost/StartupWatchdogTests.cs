using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Api.ClusterHost;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.HealthChecks;
using StackExchange.Redis;

namespace Reeve.Api.Tests.ClusterHost;

public sealed class StartupWatchdogTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly RetryClock time = new();
    private readonly StartupWatchdog watchdog;
    private int expirations;

    public StartupWatchdogTests() => watchdog = new StartupWatchdog(time);

    private void Start() => watchdog.Start(Budget, () =>
    {
        Interlocked.Increment(ref expirations);
        return Task.CompletedTask;
    });

    [Fact]
    public void The_budget_expires_once_it_has_run_out()
    {
        Start();

        time.Advance(Budget - TimeSpan.FromSeconds(1));
        expirations.Should().Be(0);

        time.Advance(TimeSpan.FromSeconds(1));
        time.Advance(Budget);
        expirations.Should().Be(1);
    }

    [Fact]
    public void Time_spent_paused_does_not_count_against_the_budget()
    {
        Start();
        time.Advance(TimeSpan.FromSeconds(40));

        watchdog.Pause();
        time.Advance(TimeSpan.FromHours(1));
        expirations.Should().Be(0);

        watchdog.Resume();
        time.Advance(TimeSpan.FromSeconds(19));
        expirations.Should().Be(0);

        time.Advance(TimeSpan.FromSeconds(1));
        expirations.Should().Be(1);
    }

    [Fact]
    public void A_pause_taken_before_the_clock_starts_holds_it_until_resumed()
    {
        watchdog.Pause();
        Start();

        time.Advance(Budget * 3);
        expirations.Should().Be(0);

        watchdog.Resume();
        time.Advance(Budget);
        expirations.Should().Be(1);
    }

    [Fact]
    public void A_host_that_has_started_is_never_expired()
    {
        Start();
        time.Advance(TimeSpan.FromSeconds(30));

        watchdog.Stop();
        time.Advance(Budget * 2);

        expirations.Should().Be(0);
    }

    [Fact]
    public async Task A_start_that_waits_between_the_pause_and_the_resume_does_not_use_up_the_budget()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IHostedService>(new PauseStartupWatchdog(watchdog));
        builder.Services.AddSingleton<IHostedService>(new SlowStart(time, TimeSpan.FromMinutes(5)));
        builder.Services.AddSingleton<IHostedService>(new ResumeStartupWatchdog(watchdog));
        using var host = builder.Build();
        Start();

        await host.StartAsync();

        expirations.Should().Be(0);
        time.Advance(Budget);
        expirations.Should().Be(1);
    }

    [Fact]
    public async Task A_start_that_waits_before_the_pause_still_counts()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IHostedService>(new SlowStart(time, TimeSpan.FromMinutes(5)));
        builder.Services.AddSingleton<IHostedService>(new PauseStartupWatchdog(watchdog));
        builder.Services.AddSingleton<IHostedService>(new ResumeStartupWatchdog(watchdog));
        using var host = builder.Build();
        Start();

        await host.StartAsync();

        expirations.Should().Be(1);
    }

    [Fact]
    public async Task A_redis_wait_longer_than_the_budget_does_not_use_it_up()
    {
        var redis = new LateRedis(time, answersAfter: Budget * 2);
        using var host = Compose(redis);
        Start();

        await StartWhileRedisIsLateAsync(host);

        expirations.Should().Be(0, "waiting for Redis is not a failed boot");
        time.Advance(Budget - TimeSpan.FromSeconds(1));
        expirations.Should().Be(0, "none of the budget was spent during the wait");
        time.Advance(TimeSpan.FromSeconds(1));
        expirations.Should().Be(1);
    }

    [Fact]
    public async Task A_hang_after_the_redis_wait_still_expires_the_budget()
    {
        var redis = new LateRedis(time, answersAfter: Budget * 2);
        using var host = Compose(redis, new SlowStart(time, Budget));
        Start();

        await StartWhileRedisIsLateAsync(host);

        expirations.Should().Be(1, "a start that hangs outside a dependency wait is still a failed boot");
    }

    private IHost Compose(LateRedis redis, IHostedService? after = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IHostedService>(new PauseStartupWatchdog(watchdog));
        builder.Services.AddSingleton<IHostedService>(new RedisStartupValidator(
            redis.Multiplexer,
            new OptionsWrapper<RedisOptions>(new RedisOptions { StartupWaitSeconds = 600 }),
            NullLogger<RedisStartupValidator>.Instance,
            time));
        builder.Services.AddSingleton<IHostedService>(new ResumeStartupWatchdog(watchdog));
        if (after is not null)
        {
            builder.Services.AddSingleton(after);
        }

        return builder.Build();
    }

    private async Task StartWhileRedisIsLateAsync(IHost host)
    {
        var start = host.StartAsync();
        while (true)
        {
            var parked = time.RetryParked.WaitAsync(Patience);
            if (await Task.WhenAny(start, parked) == start) break;
            (await parked).Should().BeTrue("the Redis wait either retries or ends");
            time.Advance(RetryClock.RedisRetry);
        }

        await start.WaitAsync(Patience);
    }

    private sealed class RetryClock : FakeTimeProvider
    {
        public static readonly TimeSpan RedisRetry = TimeSpan.FromSeconds(2);

        public SemaphoreSlim RetryParked { get; } = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == RedisRetry)
            {
                RetryParked.Release();
            }

            return timer;
        }
    }

    private sealed class LateRedis
    {
        private readonly FakeTimeProvider time;
        private readonly DateTimeOffset answersAt;

        public LateRedis(FakeTimeProvider time, TimeSpan answersAfter)
        {
            this.time = time;
            answersAt = time.GetUtcNow() + answersAfter;
            var db = Substitute.For<IDatabase>();
            db.PingAsync(Arg.Any<CommandFlags>()).Returns(_ => Ping());
            Multiplexer = Substitute.For<IConnectionMultiplexer>();
            Multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        }

        public IConnectionMultiplexer Multiplexer { get; }

        private Task<TimeSpan> Ping() =>
            time.GetUtcNow() >= answersAt
                ? Task.FromResult(TimeSpan.FromMilliseconds(1))
                : Task.FromException<TimeSpan>(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "fake: loading", null, CommandStatus.Unknown));
    }

    private sealed class SlowStart(FakeTimeProvider time, TimeSpan duration) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken)
        {
            time.Advance(duration);
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
