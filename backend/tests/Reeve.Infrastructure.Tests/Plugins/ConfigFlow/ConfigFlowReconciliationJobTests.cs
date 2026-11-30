using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Tests.Workloads;
using Reeve.Tests.Shared;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed class ConfigFlowReconciliationJobTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly CountingTime time = new();
    private int passes;

    private ConfigFlowReconciliationJob Job(ILogger<ConfigFlowReconciliationJob>? logger = null)
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        var job = new ConfigFlowReconciliationJob(
            Substitute.For<IConfigFlowStore>(), redis,
            Options.Create(new ConfigFlowOptions { ReconciliationIntervalSeconds = (int)Interval.TotalSeconds }),
            Substitute.For<IServiceScopeFactory>(), time, logger ?? NullLogger<ConfigFlowReconciliationJob>.Instance)
        {
            ReconcileForTests = _ =>
            {
                Interlocked.Increment(ref passes);
                return Task.CompletedTask;
            },
        };
        return job;
    }

    private JobUnit<ConfigFlowReconciliationJob> Host(ConfigFlowReconciliationJob job) =>
        new(job, new HeldUnitKinds(), time, NullLogger<JobUnit<ConfigFlowReconciliationJob>>.Instance);

    private static Task UntilAsync(Func<bool> condition) =>
        CountingTime.UntilAsync(condition, "the condition was expected to hold within 30 seconds");

    private async Task CutWaitShortAsync(int n)
    {
        await UntilAsync(() => time.Timers >= n);
        time.Advance(Interval);
    }

    [Fact]
    public async Task While_the_kind_is_owned_a_pass_runs_each_interval_and_none_runs_after_the_tenure_ended()
    {
        var job = Job();
        var host = Host(job);
        var context = new TestOwnedContext(ConfigFlowReconciliationJob.Key);
        using var stop = new CancellationTokenSource();

        var run = host.OnAcquiredAsync(context, stop.Token);
        await CutWaitShortAsync(1);
        await UntilAsync(() => Volatile.Read(ref passes) == 1);
        await CutWaitShortAsync(2);
        await UntilAsync(() => Volatile.Read(ref passes) == 2);

        await stop.CancelAsync();
        await host.OnLostAsync(context).WaitAsync(TimeSpan.FromSeconds(30));
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(Interval * 3);

        passes.Should().Be(2, "the loop is over with the tenure");
    }

    [Fact]
    public async Task A_pass_that_fails_does_not_end_the_loop_even_when_its_cancellation_is_not_the_stop()
    {
        var job = Job();
        var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        job.ReconcileForTests = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new OperationCanceledException(new CancellationToken(canceled: true));
            secondPass.TrySetResult();
            return Task.CompletedTask;
        };
        var host = Host(job);
        var context = new TestOwnedContext(ConfigFlowReconciliationJob.Key);
        using var stop = new CancellationTokenSource();

        var run = host.OnAcquiredAsync(context, stop.Token);
        await CutWaitShortAsync(1);
        await UntilAsync(() => Volatile.Read(ref calls) == 1);
        await CutWaitShortAsync(2);

        await secondPass.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Own_token_cancellation_during_user_reconciliation_propagates_without_warning_or_error()
    {
        using var stopping = new CancellationTokenSource();
        var userId = Guid.NewGuid();
        var store = Substitute.For<IConfigFlowStore>();
        store.GetActiveFlowIdsForUserAsync(userId, Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<string>>>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });

        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase().Returns(Substitute.For<IDatabase>());
        var endpoint = Substitute.For<System.Net.EndPoint>();
        redis.GetEndPoints(Arg.Any<bool>()).Returns([endpoint]);
        var server = Substitute.For<IServer>();
        redis.GetServer(endpoint, Arg.Any<object?>()).Returns(server);
        server.KeysAsync(
                Arg.Any<int>(), Arg.Any<RedisValue>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(_ => UserKeys(userId));

        var logger = new RecordingLogger<ConfigFlowReconciliationJob>();
        var job = new ConfigFlowReconciliationJob(
            store,
            redis,
            Options.Create(new ConfigFlowOptions()),
            Substitute.For<IServiceScopeFactory>(),
            TimeProvider.System,
            logger);

        var act = () => job.ReconcileAsync(stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Should().NotContain(entry =>
            entry.Level == LogLevel.Warning || entry.Level == LogLevel.Error);
    }

    private static async IAsyncEnumerable<RedisKey> UserKeys(Guid userId)
    {
        yield return $"configflow:user:{userId:N}:slots";
        await Task.CompletedTask;
    }
}
