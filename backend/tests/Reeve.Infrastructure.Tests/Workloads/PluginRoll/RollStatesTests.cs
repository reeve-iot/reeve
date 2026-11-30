using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class RollStatesTests
{
    private const string V = "2.6.0";
    private static readonly RollStateMeaning Done = new(IsLaggard: false, TurnSkips: true, HoldsDone: false);
    private static readonly RollStateMeaning Lags = new(IsLaggard: true, TurnSkips: false, HoldsDone: true);

    public static TheoryData<ReplicaTypeState, string?> AtAnotherVersionOrNone()
    {
        var data = new TheoryData<ReplicaTypeState, string?>();
        foreach (var state in new[]
                 {
                     ReplicaTypeState.LoadedAt, ReplicaTypeState.LoadedAtNeedsRestart,
                     ReplicaTypeState.RegisteredAtNothingRunning,
                 })
        {
            data.Add(state, "2.5.0");
            data.Add(state, "2.6.0-rc.1");
            data.Add(state, null);
        }

        return data;
    }

    public static TheoryData<ReplicaTypeState, string?, SafeModeCause> EveryStateInSafeMode()
    {
        var data = new TheoryData<ReplicaTypeState, string?, SafeModeCause>();
        foreach (var state in Enum.GetValues<ReplicaTypeState>())
        {
            foreach (var version in new[] { V, "2.5.0", null })
            {
                data.Add(state, version, SafeModeCause.Manual);
                data.Add(state, version, SafeModeCause.AutoAfterBootFailures);
            }
        }

        return data;
    }

    [Fact]
    public void Loaded_at_the_target_is_done_skipped_and_holds_nothing() =>
        RollStates.Of(ReplicaTypeState.LoadedAt, V, SafeModeCause.Off, V).Should().Be(Done);

    [Fact]
    public void Loaded_at_the_target_needing_a_restart_is_done_and_skipped() =>
        RollStates.Of(ReplicaTypeState.LoadedAtNeedsRestart, V, SafeModeCause.Off, V).Should().Be(Done);

    [Fact]
    public void Registered_at_the_target_with_nothing_running_is_done_and_skipped() =>
        RollStates.Of(ReplicaTypeState.RegisteredAtNothingRunning, V, SafeModeCause.Off, V).Should().Be(Done);

    [Theory]
    [MemberData(nameof(AtAnotherVersionOrNone))]
    public void Each_of_those_at_another_version_or_at_none_lags_and_is_not_skipped(ReplicaTypeState state, string? version) =>
        RollStates.Of(state, version, SafeModeCause.Off, V).Should().Be(Lags);

    [Theory]
    [InlineData(ReplicaTypeState.Mixed, null)]
    [InlineData(ReplicaTypeState.NotRegistered, null)]
    [InlineData(ReplicaTypeState.Starting, null)]
    [InlineData(ReplicaTypeState.Booting, null)]
    [InlineData(ReplicaTypeState.Mixed, V)]
    [InlineData(ReplicaTypeState.Starting, V)]
    public void Mixed_not_registered_starting_and_booting_lag(ReplicaTypeState state, string? version) =>
        RollStates.Of(state, version, SafeModeCause.Off, V).Should().Be(Lags);

    [Fact]
    public void Manual_safe_mode_is_not_a_laggard_is_skipped_and_does_not_hold_done() =>
        RollStates.Of(ReplicaTypeState.NotRegistered, null, SafeModeCause.Manual, V).Should().Be(Done);

    [Fact]
    public void Auto_safe_mode_is_not_a_laggard_and_is_skipped() =>
        RollStates.Of(ReplicaTypeState.NotRegistered, null, SafeModeCause.AutoAfterBootFailures, V)
            .Should().Be(Done);

    [Theory]
    [MemberData(nameof(EveryStateInSafeMode))]
    public void Safe_mode_decides_whatever_the_state_beside_it(ReplicaTypeState state, string? version, SafeModeCause safeMode) =>
        RollStates.Of(state, version, safeMode, V).Should().Be(Done);

    [Fact]
    public void No_report_lags_and_holds_done() => RollStates.NoReport.Should().Be(Lags);

    [Fact]
    public void Describe_tells_every_state_apart_and_names_the_version_it_is_at()
    {
        var described = Enum.GetValues<ReplicaTypeState>()
            .Select(s => RollStates.Describe(s, V, SafeModeCause.Off))
            .Concat([
                RollStates.Describe(ReplicaTypeState.LoadedAt, V, SafeModeCause.Manual),
                RollStates.Describe(ReplicaTypeState.LoadedAt, V, SafeModeCause.AutoAfterBootFailures),
            ])
            .ToList();

        described.Should().OnlyHaveUniqueItems();
        foreach (var state in new[]
                 {
                     ReplicaTypeState.LoadedAt, ReplicaTypeState.LoadedAtNeedsRestart,
                     ReplicaTypeState.RegisteredAtNothingRunning,
                 })
        {
            RollStates.Describe(state, "2.5.0", SafeModeCause.Off).Should().Contain("2.5.0");
        }
    }
}
