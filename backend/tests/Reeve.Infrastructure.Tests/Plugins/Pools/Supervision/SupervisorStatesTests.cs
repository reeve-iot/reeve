using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SupervisorStatesTests
{
    public static TheoryData<InstanceState, string?> Rows => new()
    {
        { new InstanceState.Starting(), nameof(SupervisorState.Starting) },
        { Running(), nameof(SupervisorState.Running) },
        { new InstanceState.Stopping(), nameof(SupervisorState.Stopping) },
        { new InstanceState.Stopped(), null },
        { Failed(InstanceFaults.StartFailed), nameof(SupervisorState.BackingOff) },
        { Failed(InstanceFaults.StopFailed), nameof(SupervisorState.BackingOff) },
        { Failed(InstanceFaults.SpecUnavailable), nameof(SupervisorState.BackingOff) },
        { Failed(InstanceFaults.SecretsUnreadable), nameof(SupervisorState.BackingOff) },
        { Failed(InstanceFaults.NotStartable), nameof(SupervisorState.Refused) },
        { Failed(InstanceFaults.LifecycleTimeout), nameof(SupervisorState.Unknown) },
        { Failed(InstanceFaults.LifecycleUnconfirmed), nameof(SupervisorState.Unknown) },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void Each_observed_state_reads_as_one_supervisor_state(InstanceState observed, string? expected) =>
        (SupervisorStates.Of(observed)?.ToString()).Should().Be(expected);

    private static InstanceState Failed(string code) => new InstanceState.Failed(new Fault(code, "text", new Dictionary<string, string>()));

    private static InstanceState Running() => new InstanceState.Running(
        [], new InstanceBuild("fixture.plugin", "sha", "digest", 1), ReadOnlyMemory<byte>.Empty,
        new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1);
}
