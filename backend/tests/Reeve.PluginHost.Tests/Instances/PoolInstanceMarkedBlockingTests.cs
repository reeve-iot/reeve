using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Tests.Loading;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

[Collection(PoolBlockMarksCollection.Name)]
public sealed class PoolInstanceMarkedBlockingTests
{
    [Fact]
    public async Task A_describe_whose_block_registration_blocks_in_its_constructor_answers_its_cancellation_and_frees_the_slot()
    {
        await using var rig = await PoolRig.StartAsync(sessionOptions: new PoolSessionOptions { MaxConcurrentInbound = 1 });
        var bystander = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(bystander));
        using var probe = new ProbeFile();
        var go = probe.Path + ".go";
        using var mark = new EnvironmentMark("POOL_BLOCK_PARKING_PROBE", probe.Path);
        try
        {
            using var cancellation = new CancellationTokenSource();
            var describe = rig.CallAsync(
                LifecycleTargets.Describe,
                new DescribeTypeRequest(rig.CreateRequest(Guid.NewGuid()).Grant.AssemblyPath, "pool-fixture", null),
                PoolPluginJson.Default.DescribeTypeRequest,
                PoolPluginJson.Default.PluginTypeDescriptor,
                null,
                cancellation.Token);
            await probe.WaitForLineAsync("constructing");

            await cancellation.CancelAsync();
            await Guarded.For(Assert.ThrowsAnyAsync<OperationCanceledException>(() => describe), "the cancelled describe to end");

            await PoolInstanceBlockingTests.AnsweredWithoutBusyAsync(rig, bystander);
        }
        finally
        {
            await File.WriteAllTextAsync(go, "go");
        }
    }
}
