using System.Collections.Frozen;
using Reeve.Infrastructure.Plugins.Cluster;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Outage;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Outage;

public sealed class SessionOutagePassTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    private static readonly Guid A = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid B = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private readonly IWorkloadClock _clock = Substitute.For<IWorkloadClock>();
    private readonly ISystemClock _systemClock = Substitute.For<ISystemClock>();
    private readonly FixedPluginConfig _plugins = new();
    private readonly FakeConfigView<DeploymentState> _deployments = new(DeploymentStates.Of());
    private readonly IAdapterSessionPresence _presence = Substitute.For<IAdapterSessionPresence>();
    private readonly IPluginInstanceOutage _outage = Substitute.For<IPluginInstanceOutage>();
    private readonly Dictionary<Guid, Queue<AdapterSessionReading>> _readings = [];

    public SessionOutagePassTests()
    {
        _clock.UtcNow.Returns(T0);
        _systemClock.UtcNow.Returns(T0);
        Enabled(A);
        _presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Next(call.Arg<Guid>())));
        _presence.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => Task.FromResult(Next(call.Arg<Guid>())));
        _outage.RecordSessionAbsentAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Guid>>([]));
    }

    private void Enabled(params Guid[] instances) => _plugins.Hold([.. instances.Select(id => (id, "adapter"))]);

    private AdapterSessionReading Next(Guid instance) =>
        _readings.TryGetValue(instance, out var queue) && queue.Count > 0
            ? queue.Count > 1 ? queue.Dequeue() : queue.Peek()
            : AdapterSessionReading.NotSessionInstance;

    private Task<AdapterSessionReading> Remembered(Guid instance) =>
        _presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), instance, Arg.Any<CancellationToken>());

    private SessionOutagePass Pass()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_presence);
        services.AddSingleton(_outage);
        return new SessionOutagePass(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _plugins, _deployments, _clock, _systemClock,
            NullLogger<SessionOutagePass>.Instance);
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
        await TickAsync(pass, TimeSpan.FromSeconds(90));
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
        await TickAsync(pass, TimeSpan.FromSeconds(60));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task Record_PassesTickReadTime()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();

        await RunUntilGraceAsync(pass);
        await TickAsync(pass, TimeSpan.FromSeconds(90) + Tick);

        await _outage.Received(1).RecordSessionAbsentAsync(A, T0 + TimeSpan.FromSeconds(90), Arg.Any<CancellationToken>());
        await _outage.Received(1).RecordSessionAbsentAsync(A, T0 + TimeSpan.FromSeconds(90) + Tick, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordThenPresentOnReread_LiftsOnlyTheMarkedIds()
    {
        var marked = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        Reads(A, AdapterSessionReading.Absent, AdapterSessionReading.Absent, AdapterSessionReading.Absent, AdapterSessionReading.Present);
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
        Reads(A, AdapterSessionReading.Absent, AdapterSessionReading.Absent, AdapterSessionReading.Absent, reread);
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

        await _presence.Received(1).ReadAsync(A, Arg.Any<CancellationToken>());
        await _outage.DidNotReceiveWithAnyArgs().LiftAsync(default, (IReadOnlyCollection<Guid>)default!, default);
    }

    [Fact]
    public async Task InstanceThatStopsBeingEnabled_StartsAFreshStreakWhenItReturns()
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);

        Enabled();
        await TickAsync(pass, TimeSpan.FromSeconds(45));
        Enabled(A);
        await TickAsync(pass, TimeSpan.FromSeconds(90));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task DisabledInstance_IsNotJudged()
    {
        _plugins.Value = _plugins.Value! with
        {
            Instances = new PluginInstanceState(
                new Dictionary<Guid, PluginInstanceRowState> { [A] = new("adapter", false, 1, "Adapter") }.ToFrozenDictionary()),
        };
        var pass = Pass();

        await RunUntilGraceAsync(pass);

        _presence.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ViewThatIsNotLoaded_ReadsNothingAndDropsEveryStreak(bool plugins)
    {
        Reads(A, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);
        var (config, deployment) = (_plugins.Value, _deployments.TryGet()!);

        if (plugins)
        {
            _plugins.Value = null;
        }
        else
        {
            _deployments.Publish(null);
        }

        _presence.ClearReceivedCalls();
        await TickAsync(pass, TimeSpan.FromSeconds(45));
        _presence.ReceivedCalls().Should().BeEmpty();
        _plugins.Value = config;
        _deployments.Publish(deployment);
        await TickAsync(pass, TimeSpan.FromSeconds(90));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task MemoryThatNamesAReplacedRow_DoesNotMarkAConnectedAdapterOffline()
    {
        Remembered(A).Returns(Task.FromResult(AdapterSessionReading.Absent));
        Reads(A, AdapterSessionReading.Present);
        var pass = Pass();

        await RunUntilGraceAsync(pass);
        await TickAsync(pass, TimeSpan.FromSeconds(180));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task ReaderThrowsForOne_NextStillRuns()
    {
        Enabled(A, B);
        Remembered(A).Throws(new InvalidOperationException("db"));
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
        Remembered(A).Throws(new InvalidOperationException("db"));
        await TickAsync(pass, TimeSpan.FromSeconds(45));
        Remembered(A).Returns(Task.FromResult(AdapterSessionReading.Absent));

        await TickAsync(pass, TimeSpan.FromSeconds(90));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
    }

    [Fact]
    public async Task RecordThrowsForOne_NextStillRuns()
    {
        Enabled(A, B);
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
        _clock.UtcNow.Returns(T0 + TimeSpan.FromSeconds(90));
        var stamping = T0 + TimeSpan.FromSeconds(90) + TimeSpan.FromHours(1);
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
        await TickAsync(pass, TimeSpan.FromSeconds(300));

        await _outage.DidNotReceiveWithAnyArgs().RecordSessionAbsentAsync(default, default, default);
        await TickAsync(pass, TimeSpan.FromSeconds(390));
        await _outage.Received(1).RecordSessionAbsentAsync(A, T0 + TimeSpan.FromSeconds(390), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AForeignCancellationInOneRead_IsAnUnknownReadingAndTheNextInstanceStillRuns()
    {
        Enabled(A, B);
        Reads(A, AdapterSessionReading.Absent);
        Reads(B, AdapterSessionReading.Present, AdapterSessionReading.Absent);
        var pass = Pass();
        await TickAsync(pass, TimeSpan.Zero);
        Remembered(A).Throws(new TaskCanceledException("the read timed out"));

        await TickAsync(pass, TimeSpan.FromSeconds(45));
        Remembered(A).Returns(Task.FromResult(AdapterSessionReading.Absent));
        await TickAsync(pass, TimeSpan.FromSeconds(135));

        await _outage.Received(1).RecordSessionAbsentAsync(B, T0 + TimeSpan.FromSeconds(135), Arg.Any<CancellationToken>());
        await _outage.DidNotReceive().RecordSessionAbsentAsync(A, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheUnitsOwnCancellation_StopsThePass()
    {
        Reads(A, AdapterSessionReading.Absent);
        Remembered(A).Throws(new OperationCanceledException());
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        var run = () => Pass().RunAsync(stopping.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }
}
