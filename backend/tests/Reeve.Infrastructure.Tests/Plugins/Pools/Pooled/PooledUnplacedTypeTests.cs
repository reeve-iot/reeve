using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledUnplacedTypeTests
{
    private const string TypeId = "acme-lock";

    [Fact]
    public async Task Verifying_a_type_without_a_pool_refuses_with_the_unplaced_code_and_text()
    {
        var verify = () => PooledPlugin.VerifyTypeAsync(
            Substitute.For<IPoolReplicas>(), TestPoolLaunches.Child(), TimeProvider.System, Substitute.For<IPooledTypeVerification>(),
            null!, TypeId, null, "1.0.0", "acme.dll", null!, CancellationToken.None);

        var thrown = (await verify.Should().ThrowAsync<PooledPluginCallException>()).Which;

        thrown.Code.Should().Be("plugin_type_unplaced");
        thrown.Message.Should().Be(
            "The plugin type 'acme-lock' is not assigned to a pool, so it does not run. Assign it to a pool in Settings > Plugins > Pools (plugin_type_unplaced).");
        thrown.AwayPoolId.Should().BeNull();
    }

    [Fact]
    public void An_unplaced_type_waits_for_a_pool_like_a_missing_pool_does()
    {
        PooledCallFailures.WaitsForPool(PooledCallFailures.TypeUnplaced(TypeId)).Should().BeTrue();
        PooledCallFailures.WaitsForPool(PooledCallFailures.PoolNotConnectedForStart(TypeId, "main")).Should().BeTrue();
        PooledCallFailures.WaitsForPool(new InvalidOperationException()).Should().BeFalse();
        PooledCallFailures.MetNoPool(PooledCallFailures.TypeUnplaced(TypeId)).Should().BeFalse();
    }

    [Fact]
    public void The_failure_mapping_of_a_session_end_without_a_pool_is_the_unplaced_failure()
    {
        var failures = TestPoolLaunches.ChildFailures();

        var mapped = failures.Map(new PoolCallException(PoolCallCodes.SessionEnded, "ended"), null, TypeId);

        mapped.Should().BeOfType<PooledPluginCallException>().Which.Code.Should().Be("plugin_type_unplaced");
        failures.Map(new PoolCallException(PoolCallCodes.SessionEnded, "ended"), "main", TypeId)
            .Should().BeOfType<PooledPluginCallException>().Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }
}
