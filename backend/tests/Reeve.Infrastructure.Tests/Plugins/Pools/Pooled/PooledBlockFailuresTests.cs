using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledBlockFailuresTests
{
    private const string BlockTypeId = "scope.fixture.block";

    [Fact]
    public void A_failure_that_met_no_pool_keeps_its_text_and_is_retryable()
    {
        var met = TestPoolLaunches.ChildFailures().PoolNotRunningForOpen("second");

        var mapped = PooledBlockFailures.Map(met, BlockTypeId);

        mapped.Should().BeOfType<PooledBlockPoolLostException>();
        ((IWorkflowCodedException)mapped).Code.Should().Be(PooledBlockCodes.PoolLost);
        mapped.Should().BeAssignableTo<HttpRequestException>();
        mapped.Message.Should().Be(met.Message).And.Contain("'second'").And.Contain("not connected");
    }

    [Fact]
    public void A_failure_of_a_replica_that_does_not_host_the_pool_becomes_a_named_block_error_with_its_text_and_is_not_retryable()
    {
        var refused = PooledCallFailures.NotPoolHost(new PoolHostRefusal("The plugin type 'scope.fixture' runs in the pool 'second', hosted by replica 'reeve-1'."));

        var mapped = PooledBlockFailures.Map(refused, BlockTypeId);

        mapped.Should().BeOfType<PooledBlockCodedException>();
        ((IWorkflowCodedException)mapped).Code.Should().Be("plugin-not-pool-host");
        mapped.Should().NotBeAssignableTo<HttpRequestException>();
        mapped.Message.Should().Be(refused.Message);
    }

    [Fact]
    public void A_failure_that_carries_a_session_end_without_a_pool_still_becomes_the_generic_lost_text()
    {
        var ended = TestPoolLaunches.ChildFailures().PoolNotRunning("second");

        var mapped = PooledBlockFailures.Map(ended, BlockTypeId);

        mapped.Should().BeOfType<PooledBlockPoolLostException>();
        mapped.Message.Should().Be(PooledBlockFailures.PoolLost(BlockTypeId).Message);
    }

    [Fact]
    public void A_block_whose_scope_is_refused_for_a_missing_proxy_address_fails_without_a_retry_and_keeps_the_text()
    {
        var refused = PooledCallFailures.ProxyAddressMissing(BlockTypeId, "second");

        var mapped = PooledBlockFailures.Map(refused, BlockTypeId);

        mapped.Should().BeOfType<PooledBlockException>();
        mapped.Should().NotBeAssignableTo<HttpRequestException>();
        mapped.Message.Should().Contain(refused.Message).And.Contain("Plugins:Pools:EgressProxy");
    }
}
