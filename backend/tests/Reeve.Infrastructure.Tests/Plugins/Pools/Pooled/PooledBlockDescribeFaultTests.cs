using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

[Collection(PoolBlockMarksCollection.Name)]
public sealed class PooledBlockDescribeFaultTests
{
    [Fact]
    public async Task A_block_that_cannot_be_described_fails_an_instance_start_of_the_assembly_s_type()
    {
        await using var rig = await PooledRig.StartAsync();
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        var types = new PooledPluginTypes(
            store, rig.Replicas, new PoolCalls(() => rig.Replicas), rig.Bindings, rig.Time,
            Options.Create(new PluginPoolsOptions { Default = { Types = [PooledRig.FixtureTypeId] } }), PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, Options.Create(new PluginsOptions()), PooledTestBudgets.Defaults, rig.Handles);
        var path = PoolFixtureAssemblies.PathOf("PluginForPool");
        Environment.SetEnvironmentVariable("POOL_BLOCK_METADATA_MARK", "set");
        try
        {
            var act = () => types.ResolveAsync(PooledRig.FixtureTypeId, path, CancellationToken.None);

            var failed = await act.Should().ThrowAsync<PooledPluginCallException>();
            failed.Which.Code.Should().Be(PluginCallCodes.FactoryFailed);
            failed.Which.Message.Should().Contain("PoolFlakyMetadataBlockFactory");
            await store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, default!, default);
        }
        finally
        {
            Environment.SetEnvironmentVariable("POOL_BLOCK_METADATA_MARK", null);
        }
    }
}
