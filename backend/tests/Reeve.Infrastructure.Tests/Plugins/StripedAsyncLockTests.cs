using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class StripedAsyncLockTests
{
    [Fact]
    public void Arbitrarily_many_source_ids_use_a_fixed_number_of_stripes()
    {
        var locks = new StripedAsyncLock(256);
        var stripes = Enumerable.Range(0, 10_000).Select(i => locks.For($"source-{i}")).ToHashSet();
        stripes.Should().HaveCount(256);
        locks.Count.Should().Be(256);
    }

    [Fact]
    public async Task Calls_for_one_source_share_a_semaphore_and_serialize()
    {
        var locks = new StripedAsyncLock();
        var semaphore = locks.For("same-source");
        locks.For("same-source").Should().BeSameAs(semaphore);
        await semaphore.WaitAsync();
        try
        {
            (await locks.For("same-source").WaitAsync(0)).Should().BeFalse();
        }
        finally
        {
            semaphore.Release();
        }
        (await locks.For("same-source").WaitAsync(0)).Should().BeTrue();
        semaphore.Release();
    }

    [Fact]
    public async Task Different_stripes_can_be_held_in_parallel()
    {
        var locks = new StripedAsyncLock();
        var first = locks.For("source-0");
        var second = Enumerable.Range(1, 1000).Select(i => locks.For($"source-{i}")).First(lockForId => !ReferenceEquals(first, lockForId));
        await first.WaitAsync();
        try
        {
            (await second.WaitAsync(0)).Should().BeTrue();
            second.Release();
        }
        finally
        {
            first.Release();
        }
    }
}
