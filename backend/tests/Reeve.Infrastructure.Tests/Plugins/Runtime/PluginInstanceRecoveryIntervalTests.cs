using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceRecoveryIntervalTests : PluginInstanceManagerExitTestBase
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan JustShort = Interval - TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services) => new ThrowingScopeFactory();

    [Fact]
    public async Task No_pass_runs_before_the_interval_elapses()
    {
        var clock = new TimerCountingTimeProvider();
        using var service = await StartSweepAsync(clock);

        await NothingFiresWithinAsync(clock, JustShort);

        service.Passes.Should().Be(0, "the configured sweep interval has not elapsed in full");
    }

    [Fact]
    public async Task A_pass_runs_when_the_interval_elapses()
    {
        var clock = new TimerCountingTimeProvider();
        using var service = await StartSweepAsync(clock);

        await FirstPassAsync(service, clock);

        service.Passes.Should().Be(1, "the first sweep runs on the interval");
    }

    [Fact]
    public async Task The_next_pass_waits_another_whole_interval()
    {
        var clock = new TimerCountingTimeProvider();
        using var service = await StartSweepAsync(clock);
        await FirstPassAsync(service, clock);

        await NothingFiresWithinAsync(clock, JustShort);
        service.Passes.Should().Be(1, "a whole interval has not elapsed since that pass");

        clock.Advance(Interval - JustShort);
        await PassesReachAsync(service, 2);
    }

    private static async Task FirstPassAsync(PluginInstanceRecoveryHostedService service, TimerCountingTimeProvider clock)
    {
        await NothingFiresWithinAsync(clock, JustShort);
        service.Passes.Should().Be(0, "the configured sweep interval has not elapsed in full");

        clock.Advance(Interval - JustShort);
        await PassesReachAsync(service, 1);
    }

    private static async Task NothingFiresWithinAsync(TimerCountingTimeProvider clock, TimeSpan span)
    {
        await clock.WaitForTimersAsync(1);
        var fired = clock.TimersFired;
        clock.Advance(span);
        clock.TimersFired.Should().Be(fired, "no wait the sweep parked is due yet");
    }

    private static async Task PassesReachAsync(PluginInstanceRecoveryHostedService service, long pass)
    {
        await Spin.UntilAsync(() => service.Passes >= pass, Bound);
    }

    private async Task<PluginInstanceRecoveryHostedService> StartSweepAsync(TimeProvider clock)
    {
        var manager = NewManager();
        var service = new PluginInstanceRecoveryHostedService(
            manager,
            new SafeModeState(isActive: false, reason: null),
            Options.Create(new PluginsOptions { InstanceSweepInterval = Interval }),
            clock, NullLogger<PluginInstanceRecoveryHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        return service;
    }

    private sealed class NoArmedTriggers : IArmedTriggerGrants
    {
        public static readonly NoArmedTriggers Instance = new();

        public IReadOnlyList<ArmedTriggerGrant> ArmedGrants() => [];

        public void RequestRearm(ArmedTriggerGrant seen)
        {
        }
    }

    private sealed class ThrowingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() =>
            throw new InvalidOperationException("no database in this test");
    }
}
