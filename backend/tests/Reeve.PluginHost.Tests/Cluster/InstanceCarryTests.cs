using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class InstanceCarryTests
{
    private static readonly InstanceBuild Build = new("pool-fixture", "sha-1", "digest-1", 3);

    private readonly RecordingLoggerFactory logs = new();

    private ILogger Logger => logs.CreateLogger("carry");

    [Fact]
    public void A_running_instance_is_written_and_read_back_with_its_build_and_generation()
    {
        var written = new HeldDehydrationContext();

        InstanceCarryContext.Write(written, new InstanceCarry.Running(Build, 7));
        var read = InstanceCarryContext.Read(HeldRehydrationContext.Of(written), Logger);

        written.Keys.Should().NotBeEmpty();
        read.Should().Be(new InstanceCarry.Running(Build, 7));
        logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public void An_instance_that_was_not_running_writes_nothing_and_is_read_back_idle()
    {
        var written = new HeldDehydrationContext();

        InstanceCarryContext.Write(written, new InstanceCarry.Idle());
        var read = InstanceCarryContext.Read(HeldRehydrationContext.Of(written), Logger);

        written.Keys.Should().BeEmpty();
        read.Should().BeOfType<InstanceCarry.Idle>();
        logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public void A_context_without_the_carry_of_this_build_arrives_idle_without_a_log_line()
    {
        var other = new HeldDehydrationContext();
        other.TryAddValue("another.participant.of.a.newer.build", "shape-2");

        var read = InstanceCarryContext.Read(HeldRehydrationContext.Of(other), Logger);

        read.Should().BeOfType<InstanceCarry.Idle>();
        logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public void A_carry_that_cannot_be_read_arrives_idle_and_is_logged_once()
    {
        var written = new HeldDehydrationContext();
        InstanceCarryContext.Write(written, new InstanceCarry.Running(Build, 7));

        var read = InstanceCarryContext.Read(HeldRehydrationContext.Of(written, unreadable: true), Logger);

        read.Should().BeOfType<InstanceCarry.Idle>();
        logs.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }
}
