using AwesomeAssertions;
using Reeve.Api.Configuration;

namespace Reeve.Api.Tests.Configuration;

public sealed class ThreadPoolFloorOptionsTests
{
    [Fact]
    public void The_floor_raises_the_pool_minimum_to_the_configured_worker_count()
    {
        ThreadPool.GetMinThreads(out var before, out var completionPorts);
        var wanted = before + 3;
        try
        {
            var applied = ThreadPoolFloorOptions.Apply(new ThreadPoolFloorOptions { MinWorkerThreads = wanted });

            ThreadPool.GetMinThreads(out var after, out _);
            applied.Should().Be(wanted);
            after.Should().Be(wanted);
        }
        finally
        {
            ThreadPool.SetMinThreads(before, completionPorts);
        }
    }

    [Fact]
    public void A_floor_below_the_runtime_minimum_leaves_the_pool_alone()
    {
        ThreadPool.GetMinThreads(out var before, out _);

        var applied = ThreadPoolFloorOptions.Apply(new ThreadPoolFloorOptions { MinWorkerThreads = 1 });

        ThreadPool.GetMinThreads(out var after, out _);
        applied.Should().Be(before);
        after.Should().Be(before);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1025)]
    public void A_floor_out_of_range_refuses_start(int workers)
    {
        var act = () => ThreadPoolFloorOptions.Apply(new ThreadPoolFloorOptions { MinWorkerThreads = workers });

        act.Should().Throw<InvalidOperationException>().WithMessage("*ThreadPool:MinWorkerThreads*");
    }
}
