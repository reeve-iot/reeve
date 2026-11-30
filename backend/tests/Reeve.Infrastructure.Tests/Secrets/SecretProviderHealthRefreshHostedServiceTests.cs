using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretProviderHealthRefreshHostedServiceTests
{
    [Fact]
    public void Snapshot_keeps_the_newer_check_when_an_older_result_arrives_late()
    {
        var snapshot = new SecretProviderHealthSnapshot();
        var newer = DateTimeOffset.Parse("2026-10-01T10:01:00Z");
        snapshot.Set("vault", "healthy", null, newer);

        snapshot.Set("vault", "degraded", "stale", newer.AddMinutes(-1));

        snapshot.Get("vault").Should().Be(new SecretProviderHealthSnapshot.Entry("healthy", null, newer));
    }

    [Fact]
    public async Task Refresh_checks_providers_in_parallel_and_bounds_a_hung_provider()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        var available = Substitute.For<ISecretProvider>();
        available.Id.Returns("available");
        available.CheckHealthAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));

        var hung = Substitute.For<ISecretProvider>();
        hung.Id.Returns("unresponsive");
        var hungCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverCompletes = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        hung.CheckHealthAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            hungCheckStarted.TrySetResult();
            return neverCompletes.Task;
        });

        var snapshot = new SecretProviderHealthSnapshot();
        var service = CreateService([available, hung], snapshot, clock);
        using var cancellation = new CancellationTokenSource();
        var refresh = service.RefreshAsync(cancellation.Token);
        await hungCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(SecretProviderHealthRefreshHostedService.ProviderTimeout);
        await refresh.WaitAsync(TimeSpan.FromSeconds(2));

        snapshot.Get("available")!.Status.Should().Be("healthy");
        snapshot.Get("available")!.CheckedAt.Should().Be(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        snapshot.Get("unresponsive")!.Status.Should().Be("degraded");
        snapshot.Get("unresponsive")!.Reason.Should().Be("health check timed out");
        snapshot.Get("unresponsive")!.CheckedAt.Should().Be(clock.GetUtcNow());
    }

    [Fact]
    public async Task Background_refresh_runs_without_http_traffic_and_repeats_on_cadence()
    {
        var clock = new SignalingFakeTimeProvider(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("vault");
        var firstCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        provider.CheckHealthAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) firstCheck.TrySetResult();
            if (call == 2) secondCheck.TrySetResult();
            return Task.FromResult(true);
        });

        var snapshot = new SecretProviderHealthSnapshot();
        var service = CreateService([provider], snapshot, clock);
        await service.StartAsync(CancellationToken.None);
        await clock.InitialDelayCreated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(SecretProviderHealthRefreshHostedService.InitialDelay);
        await firstCheck.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await clock.PeriodicTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(2));

        clock.Advance(SecretProviderHealthRefreshHostedService.RefreshInterval);
        await secondCheck.Task.WaitAsync(TimeSpan.FromSeconds(2));
        calls.Should().Be(2);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Background_refresh_continues_after_provider_throws()
    {
        var clock = new SignalingFakeTimeProvider(DateTimeOffset.Parse("2026-10-01T10:00:00Z"));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("vault");
        var firstCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var snapshot = new SecretProviderHealthSnapshot();
        string? statusAtSecondCheck = null;
        provider.CheckHealthAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstCheck.TrySetResult();
                throw new InvalidOperationException("temporary failure");
            }
            statusAtSecondCheck = snapshot.Get("vault")?.Status;
            secondCheck.TrySetResult();
            return Task.FromResult(true);
        });

        var service = CreateService([provider], snapshot, clock);
        await service.StartAsync(CancellationToken.None);
        await clock.InitialDelayCreated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(SecretProviderHealthRefreshHostedService.InitialDelay);
        await firstCheck.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await clock.PeriodicTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(2));

        clock.Advance(SecretProviderHealthRefreshHostedService.RefreshInterval);
        await secondCheck.Task.WaitAsync(TimeSpan.FromSeconds(2));

        calls.Should().Be(2);
        await service.StopAsync(CancellationToken.None);

        statusAtSecondCheck.Should().Be("degraded");
        snapshot.Get("vault")!.Status.Should().Be("healthy");
    }

    private static SecretProviderHealthRefreshHostedService CreateService(
        IReadOnlyCollection<ISecretProvider> providers, SecretProviderHealthSnapshot snapshot, TimeProvider clock) =>
        new(new SecretProviderRegistry(providers), snapshot, clock,
            NullLogger<SecretProviderHealthRefreshHostedService>.Instance);

    private sealed class SignalingFakeTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int timerCount;
        public TaskCompletionSource InitialDelayCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PeriodicTimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var count = Interlocked.Increment(ref timerCount);
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (count == 1) InitialDelayCreated.TrySetResult();
            if (count == 2) PeriodicTimerCreated.TrySetResult();
            return timer;
        }
    }
}
