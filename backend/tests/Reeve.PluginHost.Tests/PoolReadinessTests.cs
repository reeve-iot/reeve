using AwesomeAssertions;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolReadinessTests : IDisposable
{
    private readonly FilesTestDirectory directory = new();

    public void Dispose() => directory.Dispose();

    [Fact]
    public void The_marker_exists_only_while_the_session_is_connected_and_the_silo_is_active()
    {
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        var readiness = new PoolReadiness(marker, awaitsSilo: true);

        using (var session = readiness.SessionConnected())
        {
            File.Exists(marker.Path).Should().BeFalse("the silo is not active yet");
            using (var silo = readiness.SiloActive())
            {
                File.Exists(marker.Path).Should().BeTrue();
            }

            File.Exists(marker.Path).Should().BeFalse("the silo stopped");
            using var again = readiness.SiloActive();
            File.Exists(marker.Path).Should().BeTrue();
        }

        File.Exists(marker.Path).Should().BeFalse("the session ended");
    }

    [Fact]
    public void An_active_silo_without_a_session_is_not_ready()
    {
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        var readiness = new PoolReadiness(marker, awaitsSilo: true);

        using var silo = readiness.SiloActive();

        File.Exists(marker.Path).Should().BeFalse();
    }

    [Fact]
    public void A_pool_that_awaits_no_silo_is_ready_with_its_session()
    {
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        var readiness = new PoolReadiness(marker, awaitsSilo: false);

        using var session = readiness.SessionConnected();

        File.Exists(marker.Path).Should().BeTrue();
    }

    [Fact]
    public void Ending_a_part_twice_does_not_lower_what_a_later_part_raised()
    {
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        var readiness = new PoolReadiness(marker, awaitsSilo: true);
        using var session = readiness.SessionConnected();
        var first = readiness.SiloActive();
        first.Dispose();
        using var second = readiness.SiloActive();

        first.Dispose();

        File.Exists(marker.Path).Should().BeTrue();
    }

    [Fact]
    public void Without_a_marker_nothing_is_written()
    {
        var readiness = new PoolReadiness(null, awaitsSilo: true);

        using var session = readiness.SessionConnected();
        using var silo = readiness.SiloActive();

        Directory.GetFiles(directory.Root).Should().BeEmpty();
    }
}
