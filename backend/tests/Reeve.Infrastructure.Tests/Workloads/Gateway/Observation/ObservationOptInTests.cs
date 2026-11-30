using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationOptInTests
{
    private const string PluginType = "acme/adapter";
    private const string Version = "1.2.3";

    private static ObservationOptIn From(IEnumerable<string> kinds, ObservedTelemetry telemetry = ObservedTelemetry.State,
        string pluginType = PluginType, string? version = Version) =>
        ObservationOptIn.From(kinds.ToHashSet(), telemetry, pluginType, version);

    [Fact]
    public void The_opt_hash_does_not_depend_on_kind_order()
    {
        var forward = ObservationOptIn.From(new SortedSet<string>(StringComparer.Ordinal) { "a", "b", "c" },
            ObservedTelemetry.State, PluginType, Version);
        var backward = ObservationOptIn.From(new SortedSet<string>(Comparer<string>.Create((x, y) => string.CompareOrdinal(y, x)))
            { "a", "b", "c" }, ObservedTelemetry.State, PluginType, Version);

        forward.Opt.Should().Be(backward.Opt);
        forward.IsOff.Should().BeFalse();
    }

    [Fact]
    public void The_opt_hash_changes_with_every_input()
    {
        var baseline = From(["a", "b"]).Opt;

        From(["a", "c"]).Opt.Should().NotBe(baseline);
        From(["a"]).Opt.Should().NotBe(baseline);
        From(["a", "b"], ObservedTelemetry.State | ObservedTelemetry.Snapshot).Opt.Should().NotBe(baseline);
        From(["a", "b"], pluginType: "acme/other").Opt.Should().NotBe(baseline);
        From(["a", "b"], version: "1.2.4").Opt.Should().NotBe(baseline);
        From(["a", "b"], version: null).Opt.Should().NotBe(baseline);
    }

    [Fact]
    public void Kinds_that_run_together_do_not_hash_alike()
    {
        From(["a\nb"]).Opt.Should().NotBe(From(["a", "b"]).Opt);
    }

    [Fact]
    public void The_opt_hash_is_stable_for_equal_inputs()
    {
        From(["x", "y"]).Opt.Should().Be(From(["y", "x"]).Opt).And.NotBe(ObservationOptIn.OffOpt);
    }

    [Theory]
    [InlineData("state")]
    [InlineData("discovered")]
    [InlineData("health")]
    [InlineData("snapshot")]
    [InlineData("")]
    [InlineData("  ")]
    public void Reserved_or_blank_kind_names_alone_are_off(string kind)
    {
        var optIn = From([kind], ObservedTelemetry.None);

        optIn.IsOff.Should().BeTrue();
        optIn.Opt.Should().Be(ObservationOptIn.OffOpt);
        optIn.DataKinds.Should().BeEmpty();
    }

    [Fact]
    public void Reserved_kind_names_are_dropped_from_a_real_opt_in()
    {
        From(["state", "matterClusterEvent"]).Should().BeEquivalentTo(From(["matterClusterEvent"]));
        From(["state", "matterClusterEvent"]).DataKinds.Should().BeEquivalentTo(["matterClusterEvent"]);
    }

    [Fact]
    public void Telemetry_alone_opts_in()
    {
        var optIn = From([], ObservedTelemetry.Snapshot);

        optIn.IsOff.Should().BeFalse();
        optIn.Telemetry.Should().Be(ObservedTelemetry.Snapshot);
    }

    [Fact]
    public void Later_changes_to_the_plugins_set_do_not_leak_into_the_opt_in()
    {
        var kinds = new HashSet<string> { "a" };
        var optIn = ObservationOptIn.From(kinds, ObservedTelemetry.None, PluginType, Version);

        kinds.Add("b");

        optIn.DataKinds.Should().BeEquivalentTo(["a"]);
    }
}
