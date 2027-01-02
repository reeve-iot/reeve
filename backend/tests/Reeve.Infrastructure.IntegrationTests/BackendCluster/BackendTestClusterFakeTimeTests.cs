using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class BackendTestClusterFakeTimeTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly ProbeRecorder recorder = new();

    private readonly FakeTimeProvider clock = new(DateTimeOffset.UtcNow);

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(3, new SiloSetup { Services = BridgeProbeServices.For(recorder), Clock = clock });

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_grain_timer_fires_when_the_fake_clock_is_advanced_and_every_silo_stays_active()
    {
        var grain = cluster.Silos[0].Grains.GetGrain<IBridgeProbeGrain>("timed");
        await grain.StartTimerAsync("hourly", TimeSpan.FromHours(1));

        clock.Advance(TimeSpan.FromMinutes(59));
        await grain.ProbeAsync();
        recorder.FiredOn("hourly").IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromMinutes(1));
        var firedOn = await recorder.FiredOn("hourly").WaitAsync(Generous);

        firedOn.Should().Be((await grain.ProbeAsync()).Silo);
        await AssertEverySiloIsActiveAsync();
    }

    [Fact]
    public async Task A_reminder_fires_when_the_fake_clock_is_advanced_and_every_silo_stays_active()
    {
        await cluster.Silos[0].Grains.GetGrain<IBridgeProbeGrain>("reminded").RegisterReminderAsync("daily", TimeSpan.FromDays(1));
        var fired = recorder.FiredOn("daily");

        clock.Advance(TimeSpan.FromHours(23));
        fired.IsCompleted.Should().BeFalse();

        await Spin.UntilAsync(
            () =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return fired.IsCompleted;
            },
            Generous,
            "the reminder did not follow the fake clock");

        await AssertEverySiloIsActiveAsync();
    }

    [Fact]
    public async Task A_reminder_fires_when_the_fake_clock_stops_less_than_a_millisecond_before_it_is_due()
    {
        var due = TimeSpan.FromHours(1);
        await cluster.Silos[0].Grains.GetGrain<IBridgeProbeGrain>("reminded")
            .RegisterReminderAsync("between-milliseconds", due + TimeSpan.FromMicroseconds(500));

        clock.Advance(due);

        await recorder.FiredOn("between-milliseconds").WaitAsync(Generous);
    }

    private async Task AssertEverySiloIsActiveAsync()
    {
        (await cluster.ActiveSiloNamesAsync()).Should().HaveCount(3);
        cluster.Silos.Should().OnlyContain(silo => silo.FatalError == null && silo.Replicas.Active.Count == 3);
    }
}
