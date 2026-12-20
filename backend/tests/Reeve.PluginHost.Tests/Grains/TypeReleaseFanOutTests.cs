using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.Messaging;
using System.Collections.Immutable;
using System.Net;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.PluginHost.Tests.Grains;

public sealed class TypeReleaseFanOutTests
{
    private const string Type = "pool-fixture";

    private static readonly SiloAddress First = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11111), 1);
    private static readonly SiloAddress Second = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11112), 1);
    private static readonly SiloAddress Third = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11113), 1);

    [Fact]
    public async Task Every_active_silo_is_asked_once_and_a_release_everywhere_succeeds()
    {
        var silos = new ScriptedSilos(First, Second, Third);
        var releases = new ScriptedReleases();

        var outcomes = await FanOut(silos, releases).RunAsync(Type, CancellationToken.None);

        outcomes.Should().Equal(new SiloRelease.Released(First), new SiloRelease.Released(Second), new SiloRelease.Released(Third));
        releases.Asked.Should().BeEquivalentTo([(First, Type), (Second, Type), (Third, Type)]);
    }

    [Fact]
    public async Task A_silo_that_left_before_it_answered_is_departed_and_the_others_are_still_released()
    {
        var silos = new ScriptedSilos(First, Second);
        var releases = new ScriptedReleases { Answer = silo => silo == Second ? Leaving(silos, silo, new CallResult.Unreachable()) : new CallResult.Ok(ReadOnlyMemory<byte>.Empty) };

        var outcomes = await FanOut(silos, releases).RunAsync(Type, CancellationToken.None);

        outcomes.Should().Equal(new SiloRelease.Released(First), new SiloRelease.Departed(Second));
    }

    [Fact]
    public async Task A_departed_silo_does_not_make_the_release_throw()
    {
        var silos = new ScriptedSilos(First, Second);
        var releases = new ScriptedReleases { Answer = silo => silo == Second ? Leaving(silos, silo, new CallResult.Unconfirmed()) : new CallResult.Ok(ReadOnlyMemory<byte>.Empty) };

        var release = () => FanOut(silos, releases).EnsureAsync(Type, CancellationToken.None);

        await release.Should().NotThrowAsync();
    }

    [Theory]
    [MemberData(nameof(Unanswered))]
    public async Task An_active_silo_that_does_not_answer_failed_and_the_release_says_so(CallResult unanswered)
    {
        var silos = new ScriptedSilos(First, Second);
        var releases = new ScriptedReleases { Answer = silo => silo == Second ? unanswered : new CallResult.Ok(ReadOnlyMemory<byte>.Empty) };
        var fanOut = FanOut(silos, releases);

        var outcomes = await fanOut.RunAsync(Type, CancellationToken.None);
        var release = () => fanOut.EnsureAsync(Type, CancellationToken.None);

        outcomes[0].Should().Be(new SiloRelease.Released(First));
        outcomes[1].Should().BeOfType<SiloRelease.Failed>().Which.Silo.Should().Be(Second);
        (await release.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("1 of 2");
    }

    [Fact]
    public async Task A_silo_that_refuses_the_release_failed_with_its_reason()
    {
        var silos = new ScriptedSilos(First);
        var releases = new ScriptedReleases { Answer = _ => new CallResult.Failed(new Fault("handler_failed", "The plugin type could not be released on this silo.", new Dictionary<string, string>())) };

        var outcomes = await FanOut(silos, releases).RunAsync(Type, CancellationToken.None);

        outcomes.Should().Equal(new SiloRelease.Failed(First, "The plugin type could not be released on this silo."));
    }

    [Fact]
    public async Task A_cluster_without_an_active_silo_releases_nothing_and_does_not_throw()
    {
        var release = () => FanOut(new ScriptedSilos(), new ScriptedReleases()).EnsureAsync(Type, CancellationToken.None);

        await release.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_silo_that_never_answers_ends_with_the_bound_and_does_not_hang_the_release()
    {
        var time = new FakeTimeProvider();
        var silos = new ScriptedSilos(First, Second);
        var grains = new HangingGrains(Second);
        var releases = new GrainSiloReleases(grains.Factory, time);
        var fanOut = new TypeReleaseFanOut(silos, releases, NullLogger.Instance);

        var running = fanOut.RunAsync(Type, CancellationToken.None);
        await grains.Hung;
        silos.Leave(Second);
        time.Advance(TypeReleaseFanOut.Bound);
        var outcomes = await running.WaitAsync(TimeSpan.FromSeconds(60));

        outcomes.Should().Equal(new SiloRelease.Released(First), new SiloRelease.Departed(Second));
    }

    [Fact]
    public async Task An_active_silo_that_never_answers_failed_within_the_health_deadline_and_the_others_are_released()
    {
        var time = new FakeTimeProvider();
        var silos = new ScriptedSilos(First, Second);
        var grains = new HangingGrains(Second);
        var fanOut = new TypeReleaseFanOut(silos, new GrainSiloReleases(grains.Factory, time), NullLogger.Instance);

        var running = fanOut.RunAsync(Type, CancellationToken.None);
        await grains.Hung;
        time.Advance(PoolDeadlines.Health - TimeSpan.FromTicks(1));
        running.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromTicks(1));
        var outcomes = await running.WaitAsync(TimeSpan.FromSeconds(30));

        outcomes[0].Should().Be(new SiloRelease.Released(First));
        outcomes[1].Should().BeOfType<SiloRelease.Failed>().Which.Reason.Should().Contain("did not confirm");
    }

    [Fact]
    public async Task A_silo_that_holds_no_release_grain_failed_and_the_release_names_that_reason()
    {
        var time = new FakeTimeProvider();
        var silos = new ScriptedSilos(First);
        var grains = new HangingGrains(First) { Failure = new SiloHoldsNoReleaseGrainException() };
        var fanOut = new TypeReleaseFanOut(silos, new GrainSiloReleases(grains.Factory, time), NullLogger.Instance);

        var outcomes = await fanOut.RunAsync(Type, CancellationToken.None);

        outcomes.Should().ContainSingle().Which.Should().BeOfType<SiloRelease.Failed>().Which.Reason.Should().Contain("holds no release grain");
    }

    [Fact]
    public void Only_a_member_in_the_active_status_is_an_active_silo()
    {
        var statuses = new[] { SiloStatus.Active, SiloStatus.Joining, SiloStatus.ShuttingDown, SiloStatus.Stopping, SiloStatus.Dead };
        var members = statuses.Select((status, index) => new ClusterMember(SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 12000 + index), 1), status, $"silo-{index}")).ToList();
        var silos = new ClusterSilos(new FixedMembership(members));

        silos.Active().Should().Equal(members[0].SiloAddress);
        silos.IsActive(members[0].SiloAddress).Should().BeTrue();
        members.Skip(1).Select(member => silos.IsActive(member.SiloAddress)).Should().AllBeEquivalentTo(false);
        silos.IsActive(SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 13000), 1)).Should().BeFalse();
    }

    [Fact]
    public async Task A_gateway_too_busy_to_take_the_release_is_read_as_a_silo_that_could_not_be_reached()
    {
        var time = new FakeTimeProvider();
        var silos = new ScriptedSilos(First);
        var grains = new HangingGrains(First) { Failure = new GatewayTooBusyException() };
        var fanOut = new TypeReleaseFanOut(silos, new GrainSiloReleases(grains.Factory, time), NullLogger.Instance);

        var outcomes = await fanOut.RunAsync(Type, CancellationToken.None);

        outcomes.Should().ContainSingle().Which.Should().BeOfType<SiloRelease.Failed>().Which.Reason.Should().Contain("could not be reached");
    }

    public static TheoryData<CallResult> Unanswered() => new()
    {
        new CallResult.Unreachable(),
        new CallResult.Unconfirmed(),
        new CallResult.NotRunning(),
    };

    private static TypeReleaseFanOut FanOut(ScriptedSilos silos, ScriptedReleases releases) => new(silos, releases, NullLogger.Instance);

    private static CallResult Leaving(ScriptedSilos silos, SiloAddress silo, CallResult result)
    {
        silos.Leave(silo);
        return result;
    }

    private sealed class FixedMembership(IReadOnlyList<ClusterMember> members) : IClusterMembershipService
    {
        public ClusterMembershipSnapshot CurrentSnapshot { get; } = new(members.ToImmutableDictionary(member => member.SiloAddress), new MembershipVersion(1));

        public IAsyncEnumerable<ClusterMembershipSnapshot> MembershipUpdates => throw new NotSupportedException();

        public ValueTask Refresh(MembershipVersion targetVersion = default, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public Task<bool> TryKill(SiloAddress siloAddress) => Task.FromResult(false);
    }

    private sealed class ScriptedSilos(params SiloAddress[] active) : IActiveSilos
    {
        private readonly HashSet<SiloAddress> members = [.. active];
        private readonly List<SiloAddress> order = [.. active];

        public IReadOnlyList<SiloAddress> Active()
        {
            lock (members)
            {
                return [.. order.Where(members.Contains)];
            }
        }

        public bool IsActive(SiloAddress silo)
        {
            lock (members)
            {
                return members.Contains(silo);
            }
        }

        public void Leave(SiloAddress silo)
        {
            lock (members)
            {
                members.Remove(silo);
            }
        }
    }

    private sealed class ScriptedReleases : ISiloReleases
    {
        private readonly List<(SiloAddress, string)> asked = [];

        public Func<SiloAddress, CallResult> Answer { get; set; } = _ => new CallResult.Ok(ReadOnlyMemory<byte>.Empty);

        public IReadOnlyList<(SiloAddress Silo, string Type)> Asked
        {
            get
            {
                lock (asked)
                {
                    return [.. asked];
                }
            }
        }

        public Task<CallResult> ReleaseAsync(SiloAddress silo, string pluginTypeId, TimeSpan deadline, CancellationToken cancellationToken)
        {
            lock (asked)
            {
                asked.Add((silo, pluginTypeId));
            }

            return Task.FromResult(Answer(silo));
        }
    }

    public sealed class HangingGrains
    {
        private readonly SiloAddress hanging;
        private readonly TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HangingGrains(SiloAddress hanging)
        {
            this.hanging = hanging;
            var proxy = DispatchProxy.Create<IGrainFactory, ReleaseGrainFactory>();
            ((ReleaseGrainFactory)proxy).Owner = this;
            Factory = proxy;
        }

        public IGrainFactory Factory { get; }

        public Exception? Failure { get; init; }

        public Task Hung => arrived.Task;

        internal ISiloTypeReleaseGrain GrainOf(string key) =>
            new ReleaseGrain(key == hanging.ToParsableString(), Failure, arrived);
    }

    public class ReleaseGrainFactory : DispatchProxy
    {
        internal HangingGrains Owner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod is { Name: "GetGrain", IsGenericMethod: true } && args is [string key, ..]
                ? Owner.GrainOf(key)
                : throw new NotSupportedException($"The grain factory double does not answer {targetMethod?.Name}.");
    }

    private sealed class ReleaseGrain(bool hangs, Exception? failure, TaskCompletionSource arrived) : ISiloTypeReleaseGrain
    {
        public async Task<CallResult> Release(string pluginTypeId)
        {
            if (failure is not null)
            {
                throw failure;
            }

            if (!hangs)
            {
                return new CallResult.Ok(ReadOnlyMemory<byte>.Empty);
            }

            arrived.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return new CallResult.Ok(ReadOnlyMemory<byte>.Empty);
        }
    }
}
