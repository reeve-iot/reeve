using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Api.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadReauthSweepServiceTests
{
    [Fact]
    public async Task A_cancellation_not_caused_by_shutdown_does_not_end_the_sweep_loop()
    {
        var calls = 0;
        var secondSweep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = Substitute.For<IWorkloadTokenService>();
        tokens.GetNearExpiryAsync(Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<WorkloadTokenInfo>>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new OperationCanceledException(new CancellationToken(canceled: true));
                }

                secondSweep.TrySetResult();
                return Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>([]);
            });

        using var provider = new ServiceCollection().AddSingleton(tokens).BuildServiceProvider();
        var time = new TimerSignalingTime(new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero));
        using var service = new WorkloadReauthSweepService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IWorkloadSessionRegistry>(),
            Substitute.For<ISystemClock>(),
            time,
            Options.Create(new WorkloadGatewayOptions()),
            NullLogger<WorkloadReauthSweepService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await time.NextTimerAsync();
        time.Advance(TimeSpan.FromSeconds(60));
        await time.NextTimerAsync();
        time.Advance(TimeSpan.FromSeconds(60));
        await secondSweep.Task.WaitAsync(TimeSpan.FromSeconds(10));

        secondSweep.Task.IsCompleted.Should().BeTrue("a foreign cancellation is logged and the next interval sweeps again");
        service.ExecuteTask!.IsCompleted.Should().BeFalse();
        await service.StopAsync(CancellationToken.None);
    }

    private sealed class TimerSignalingTime(DateTimeOffset start) : TimeProvider
    {
        private readonly FakeTimeProvider inner = new(start);
        private readonly SemaphoreSlim created = new(0);

        public void Advance(TimeSpan by) => inner.Advance(by);

        public async Task NextTimerAsync()
        {
            if (!await created.WaitAsync(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The loop armed no delay.");
        }

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            created.Release();
            return timer;
        }
    }
}
