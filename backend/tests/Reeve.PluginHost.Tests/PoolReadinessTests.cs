using AwesomeAssertions;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolReadinessTests : IDisposable
{
    private readonly FilesTestDirectory directory = new();

    public void Dispose() => directory.Dispose();

    [Fact]
    public void The_marker_exists_only_while_the_silo_is_active()
    {
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        var readiness = new PoolReadiness(marker);

        File.Exists(marker.Path).Should().BeFalse("the silo is not active yet");
        using (var silo = readiness.SiloActive())
        {
            File.Exists(marker.Path).Should().BeTrue();
        }

        File.Exists(marker.Path).Should().BeFalse("the silo stopped");
        using var again = readiness.SiloActive();
        File.Exists(marker.Path).Should().BeTrue();
    }

    [Fact]
    public void Ending_a_part_twice_does_not_lower_what_a_later_part_raised()
    {
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        var readiness = new PoolReadiness(marker);
        var first = readiness.SiloActive();
        first.Dispose();
        using var second = readiness.SiloActive();

        first.Dispose();

        File.Exists(marker.Path).Should().BeTrue();
    }

    [Fact]
    public void Without_a_marker_nothing_is_written()
    {
        var readiness = new PoolReadiness(null);

        using var silo = readiness.SiloActive();

        Directory.GetFiles(directory.Root).Should().BeEmpty();
    }
}
