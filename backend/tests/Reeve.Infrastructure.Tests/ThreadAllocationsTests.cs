using AwesomeAssertions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class ThreadAllocationsTests
{
    private static object? _sink;

    [Fact]
    public void A_call_that_allocates_every_time_is_measured_as_allocating()
    {
        ThreadAllocations.During(1_000, () => _sink = new byte[64]).Should().BeGreaterThan(0);
    }

    [Fact]
    public void A_call_that_allocates_only_once_is_measured_as_allocating_nothing()
    {
        var first = true;

        ThreadAllocations.During(1_000, () =>
        {
            if (!first)
                return;
            first = false;
            _sink = new byte[64];
        }).Should().Be(0);
    }

    [Fact]
    public void A_call_that_allocates_nothing_is_measured_as_zero()
    {
        var counter = 0;

        ThreadAllocations.During(1_000, () => counter++).Should().Be(0);
    }
}
