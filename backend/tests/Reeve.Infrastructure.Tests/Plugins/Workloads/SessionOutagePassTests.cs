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
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class SessionOutagePassTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    private static readonly Guid A = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid B = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private readonly IWorkloadClock _clock = Substitute.For<IWorkloadClock>();
    private readonly ISystemClock _systemClock = Substitute.For<ISystemClock>();
    private readonly IPluginInstanceRoster _roster = Substitute.For<IPluginInstanceRoster>();
    private readonly IAdapterSessionPresence _presence = Substitute.For<IAdapterSessionPresence>();
    private readonly IPluginInstanceOutage _outage = Substitute.For<IPluginInstanceOutage>();
    private readonly Dictionary<Guid, Queue<AdapterSessionReading>> _readings = [];

    public SessionOutagePassTests()
    {
        _clock.UtcNow.Returns(T0);
        _systemClock.UtcNow.Returns(T0);
        _roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([A]));
        _presence.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            Task.FromResult(_readings.TryGetValue(call.Arg<Guid>(), out var queue) && queue.Count > 0
                ? queue.Count > 1 ? queue.Dequeue() : queue.Peek()
                : AdapterSessionReading.NotSessionInstance));
        _outage.RecordSessionAbsentAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Guid>>([]));
    }

    private SessionOutagePass Pass(WorkloadGatewayOptions? options = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_roster);
        services.AddSingleton(_presence);
        services.AddSingleton(_outage);
        return new SessionOutagePass(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _clock, _systemClock,
            Options.Create(options ?? new WorkloadGatewayOptions()), NullLogger<SessionOutagePass>.Instance);
    }

    private void Reads(Guid instance, params AdapterSessionReading[] readings) => _readings[instance] = new Queue<AdapterSessionReading>(readings);

    private async Task TickAsync(SessionOutagePass pass, TimeSpan after)
    {
        _clock.UtcNow.Returns(T0 + after);
        _systemClock.UtcNow.Returns(T0 + after);
        await pass.RunAsync(CancellationToken.None);
    }

    private async Task RunUntilGraceAsync(SessionOutagePass pass)
    {
        await TickAsync(pass, TimeSpan.Zero);
        await TickAsync(pass, TimeSpan.FromSeconds(180));
    }

    [Fact]
    public async Task Present_WritesNothing()
    {
        Reads(A, AdapterSessionReading.Present);
        var pass = Pass();

        await RunUntilGraceAsync(pass);

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task AbsentWithinGrace_WritesNothing()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();

        await TickAsync(pass, TimeSpan.Zero);
        await TickAsync(pass, TimeSpan.FromSeconds(150));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task Record_PassesTickReadTime()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();

        await RunUntilGraceAsync(pass);
        await TickAsync(pass, TimeSpan.FromSeconds(180) + Tick);

        await _outage.Received(1).RecordSessionAbsentAsync(A, T0 + TimeSpan.FromSeconds(180), Arg.Any<CancellationToken>());
        await _outage.Received(1).RecordSessionAbsentAsync(A, T0 + TimeSpan.FromSeconds(180) + Tick, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GraceFollowsInstallFenceMaxHold()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass(new WorkloadGatewayOptions { InstallFenceMaxHoldSeconds = 300 });

        await RunUntilGraceAsync(pass);
        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
        await TickAsync(pass, TimeSpan.FromSeconds(360));

        await _outage.Received(1).RecordSessionAbsentAsync(A, T0 + TimeSpan.FromSeconds(360), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordThenPresentOnReread_LiftsOnlyTheMarkedIds()
    {
        var marked = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        Reads(A, AdapterSessionReading.Absent, AdapterSessionReading.Absent, AdapterSessionReading.Present);
        _outage.RecordSessionAbsentAsync(A, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Guid>>(marked));
        var pass = Pass();

        await RunUntilGraceAsync(pass);

        await _outage.Received(1).LiftAsync(A, Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.OrderBy(i => i).SequenceEqual(marked.OrderBy(i => i))), Arg.Any<CancellationToken>());
        await _outage.DidNotReceive().LiftAsync(A, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(AdapterSessionReading.Absent)]
    [InlineData(AdapterSessionReading.Unknown)]
    [InlineData(AdapterSessionReading.NotSessionInstance)]
    public async Task RecordThenAnythingButPresentOnReread_LiftsNothing(AdapterSessionReading reread)
    {
        Reads(A, AdapterSessionReading.Absent, AdapterSessionReading.Absent, reread);
        _outage.RecordSessionAbsentAsync(A, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Guid>>([Guid.NewGuid()]));
        var pass = Pass();

        await RunUntilGraceAsync(pass);

        await _outage.Received(1).RecordSessionAbsentAsync(A, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await _outage.DidNotReceiveWithAnyArgs().LiftAsync(default, (IReadOnlyCollection<Guid>)default!, default);
    }

    [Fact]
    public async Task RecordedNothing_DoesNotReadAgainOrLift()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();

        await RunUntilGraceAsync(pass);

        await _presence.Received(2).ReadAsync(A, Arg.Any<CancellationToken>());
        await _outage.DidNotReceiveWithAnyArgs().LiftAsync(default, (IReadOnlyCollection<Guid>)default!, default);
    }

    [Fact]
    public async Task InstanceLeavingTheRoster_StartsAFreshStreakWhenItReturns()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);

        _roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([]));
        await TickAsync(pass, TimeSpan.FromSeconds(90));
        _roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([A]));
        await TickAsync(pass, TimeSpan.FromSeconds(180));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task RosterFault_DropsEveryStreak()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);

        _roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("db"));
        var faulted = () => TickAsync(pass, TimeSpan.FromSeconds(90));
        await faulted.Should().ThrowAsync<InvalidOperationException>();
        _roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([A]));
        await TickAsync(pass, TimeSpan.FromSeconds(180));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task ReaderThrowsForOne_NextStillRuns()
    {
        _roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([A, B]));
        _presence.ReadAsync(A, Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("db"));
        Reads(B, AdapterSessionReading.Absent);
        var pass = Pass();

        await RunUntilGraceAsync(pass);

        await _outage.DidNotReceive().RecordSessionAbsentAsync(A, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await _outage.Received(1).RecordSessionAbsentAsync(B, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReaderFaultBetweenAbsentTicks_BreaksTheStreak()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);
        _presence.ReadAsync(A, Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("db"));
        await TickAsync(pass, TimeSpan.FromSeconds(90));
        _presence.ReadAsync(A, Arg.Any<CancellationToken>()).Returns(Task.FromResult(AdapterSessionReading.Absent));

        await TickAsync(pass, TimeSpan.FromSeconds(180));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task RecordThrowsForOne_NextStillRuns()
    {
        _roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([A, B]));
        Reads(A, AdapterSessionReading.Absent);
        Reads(B, AdapterSessionReading.Absent);
        _outage.RecordSessionAbsentAsync(A, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("db"));
        var pass = Pass();

        await RunUntilGraceAsync(pass);

        await _outage.Received(1).RecordSessionAbsentAsync(B, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Record_BoundComesFromTheClockThatStampsLastSeen()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);
        _clock.UtcNow.Returns(T0 + TimeSpan.FromSeconds(180));
        var stamping = T0 + TimeSpan.FromSeconds(180) + TimeSpan.FromHours(1);
        _systemClock.UtcNow.Returns(stamping);

        await pass.RunAsync(CancellationToken.None);

        await _outage.Received(1).RecordSessionAbsentAsync(A, stamping, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reset_CountsTheNextAbsenceFromItsFirstTick()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);

        pass.Reset();
        await TickAsync(pass, TimeSpan.FromSeconds(600));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
        await TickAsync(pass, TimeSpan.FromSeconds(780));
        await _outage.Received(1).RecordSessionAbsentAsync(A, T0 + TimeSpan.FromSeconds(780), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AForeignCancellationInOneRead_IsAnUnknownReadingAndTheNextInstanceStillRuns()
    {
        _roster.ListEnabledAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([A, B]));
        Reads(A, AdapterSessionReading.Absent);
        Reads(B, AdapterSessionReading.Present, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);
        _presence.ReadAsync(A, Arg.Any<CancellationToken>()).Throws(new TaskCanceledException("the read timed out"));

        await TickAsync(pass, TimeSpan.FromSeconds(90));
        _presence.ReadAsync(A, Arg.Any<CancellationToken>()).Returns(Task.FromResult(AdapterSessionReading.Absent));
        await TickAsync(pass, TimeSpan.FromSeconds(270));

        await _outage.Received(1).RecordSessionAbsentAsync(B, T0 + TimeSpan.FromSeconds(270), Arg.Any<CancellationToken>());
        await _outage.DidNotReceive().RecordSessionAbsentAsync(A, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheUnitsOwnCancellation_StopsThePass()
    {
        Reads(A, AdapterSessionReading.Absent);
        _presence.ReadAsync(A, Arg.Any<CancellationToken>()).Throws(new OperationCanceledException());
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        var run = () => Pass().RunAsync(stopping.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }
}
