using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Outage;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadPresenceSweepOwnedUnitTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly IWorkloadPresenceStore _store = Substitute.For<IWorkloadPresenceStore>();
    private readonly ISessionOutagePass _pass = Substitute.For<ISessionOutagePass>();
    private readonly SemaphoreSlim _sweeps = new(0);
    private readonly SemaphoreSlim _passes = new(0);
    private readonly TimerCountingTimeProvider _ticks = new();
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private WorkloadPresenceSweepOwnedUnit Unit()
    {
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var sweeper = new WorkloadPresenceSweeper(
            _store, Substitute.For<IWorkloadPresenceNotifier>(), clock, NullLogger<WorkloadPresenceSweeper>.Instance);
        return new WorkloadPresenceSweepOwnedUnit(
            sweeper, _pass, Options.Create(new WorkloadGatewayOptions { PresenceSweepSeconds = 1 }),
            NullLogger<WorkloadPresenceSweepOwnedUnit>.Instance, _ticks);
    }

    [Fact]
    public async Task ThrowingPass_SweepStillRuns_BothRunOnSecondTick()
    {
        _store.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _sweeps.Release();
            return ValueTask.FromResult<IReadOnlyList<WorkloadPresenceEntry>>([]);
        });
        _pass.RunAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _passes.Release();
            return Task.FromException(new InvalidOperationException("pass"));
        });
        var unit = Unit();

        await unit.StartAsync(CancellationToken.None);
        try
        {
            await TwiceAsync();
        }
        finally
        {
            await unit.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ThrowingSweep_PassStillRuns_BothRunOnSecondTick()
    {
        _store.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _sweeps.Release();
            return ValueTask.FromException<IReadOnlyList<WorkloadPresenceEntry>>(new InvalidOperationException("redis"));
        });
        _pass.RunAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _passes.Release();
            return Task.CompletedTask;
        });
        var unit = Unit();

        await unit.StartAsync(CancellationToken.None);
        try
        {
            await TwiceAsync();
        }
        finally
        {
            await unit.StopAsync(CancellationToken.None);
        }
    }

    private async Task TwiceAsync()
    {
        for (var tick = 1; tick <= 2; tick++)
        {
            if (tick > 1) await _ticks.AdvanceOnceCreatedAsync(1, Interval);
            (await _sweeps.WaitAsync(Patience)).Should().BeTrue($"the sweep runs on tick {tick}");
            (await _passes.WaitAsync(Patience)).Should().BeTrue($"the pass runs on tick {tick}");
        }
    }

    [Fact]
    public async Task EveryTenure_ResetsThePassBeforeItsFirstRun()
    {
        var order = new List<string>();
        _pass.When(p => p.Reset()).Do(_ => { lock (order) order.Add("reset"); });
        _pass.RunAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            lock (order) order.Add("run");
            _passes.Release();
            return Task.CompletedTask;
        });
        var unit = Unit();

        for (var tenure = 0; tenure < 2; tenure++)
        {
            await unit.StartAsync(CancellationToken.None);
            (await _passes.WaitAsync(Patience)).Should().BeTrue();
            await unit.StopAsync(CancellationToken.None);
        }

        lock (order)
        {
            order.Where(o => o == "reset").Should().HaveCount(2);
            order[0].Should().Be("reset");
            order.Skip(1).SkipWhile(o => o == "run").First().Should().Be("reset");
        }
    }

    [Fact]
    public async Task AnAbsenceSeenInAnEarlierTenure_CountsForNothingInTheNext()
    {
        var clock = new MovableClock(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
        var presence = Substitute.For<IAdapterSessionPresence>();
        var reads = new SemaphoreSlim(0);
        presence.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            reads.Release();
            return Task.FromResult(AdapterSessionReading.Absent);
        });
        var outage = Substitute.For<IPluginInstanceOutage>();
        outage.RecordSessionAbsentAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Guid>>([]));
        var roster = Substitute.For<IPluginInstanceRoster>();
        roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([Guid.NewGuid()]));
        var sweepAllowed = new SemaphoreSlim(0);
        async Task<IReadOnlyList<WorkloadPresenceEntry>> SweepWhenAllowedAsync(CancellationToken ct)
        {
            _sweeps.Release();
            await sweepAllowed.WaitAsync(ct);
            return [];
        }
        _store.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<IReadOnlyList<WorkloadPresenceEntry>>(SweepWhenAllowedAsync(call.Arg<CancellationToken>())));
        var scopes = new ServiceCollection().AddSingleton(roster).AddSingleton(presence).AddSingleton(outage)
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var options = Options.Create(new WorkloadGatewayOptions { PresenceSweepSeconds = 1 });
        var pass = new SessionOutagePass(scopes, clock, clock, NullLogger<SessionOutagePass>.Instance);
        var sweeper = new WorkloadPresenceSweeper(
            _store, Substitute.For<IWorkloadPresenceNotifier>(), clock, NullLogger<WorkloadPresenceSweeper>.Instance);
        var unit = new WorkloadPresenceSweepOwnedUnit(
            sweeper, pass, options, NullLogger<WorkloadPresenceSweepOwnedUnit>.Instance, _ticks);

        await unit.StartAsync(CancellationToken.None);
        await LetFirstSweepRunAsync(sweepAllowed);
        (await reads.WaitAsync(Patience)).Should().BeTrue("the first tenure sees the absence begin");
        await unit.StopAsync(CancellationToken.None);

        clock.Now += TimeSpan.FromMinutes(10);
        await unit.StartAsync(CancellationToken.None);
        try
        {
            await LetFirstSweepRunAsync(sweepAllowed);
            (await reads.WaitAsync(Patience)).Should().BeTrue("the second tenure's first tick");
            await AwaitTickAsync();
            await outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);

            clock.Now += TimeSpan.FromMinutes(10);
            sweepAllowed.Release();
            (await reads.WaitAsync(Patience)).Should().BeTrue("the second tenure's next tick");
            await AwaitTickAsync();
            await outage.ReceivedWithAnyArgs(1).RecordSessionAbsentAsync(default, default, default);
        }
        finally
        {
            await unit.StopAsync(CancellationToken.None);
        }
    }

    private async Task LetFirstSweepRunAsync(SemaphoreSlim sweepAllowed)
    {
        (await _sweeps.WaitAsync(Patience)).Should().BeTrue("a tenure sweeps at once");
        sweepAllowed.Release();
    }

    private async Task AwaitTickAsync()
    {
        await _ticks.WaitForTimersAsync(1);
        _ticks.Advance(Interval);
        (await _sweeps.WaitAsync(Patience)).Should().BeTrue("the next tick starts with its sweep");
    }

    private sealed class MovableClock(DateTimeOffset start) : IWorkloadClock, ISystemClock
    {
        private long _ticks = start.UtcTicks;

        public DateTimeOffset Now
        {
            get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
        }

        public DateTimeOffset UtcNow => Now;
    }
}
