using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolReadinessTests
{
    [Fact]
    public void The_pool_is_active_only_while_the_silo_is_active()
    {
        var readiness = new PoolReadiness();

        readiness.IsActive.Should().BeFalse("the silo is not active yet");
        using (var silo = readiness.SiloActive())
        {
            readiness.IsActive.Should().BeTrue();
        }

        readiness.IsActive.Should().BeFalse("the silo stopped");
        using var again = readiness.SiloActive();
        readiness.IsActive.Should().BeTrue();
    }

    [Fact]
    public void Ending_a_part_twice_does_not_lower_what_a_later_part_raised()
    {
        var readiness = new PoolReadiness();
        var first = readiness.SiloActive();
        first.Dispose();
        using var second = readiness.SiloActive();

        first.Dispose();

        readiness.IsActive.Should().BeTrue();
    }
}
