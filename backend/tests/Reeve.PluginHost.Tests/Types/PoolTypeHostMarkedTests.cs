using AwesomeAssertions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Tests.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

[Collection(PoolBlockMarksCollection.Name)]
public sealed class PoolTypeHostMarkedTests
{
    [Fact]
    public async Task Types_of_a_context_are_found_once_and_a_retired_context_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        await rig.OpenScopeAsync(id, "sha-a");
        await rig.OpenScopeAsync(other, "sha-b");
        using var constructions = new ProbeFile();
        using var mark = new EnvironmentMark("POOL_SUBSCRIBER_CONSTRUCTION_LOG", constructions.Path);
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        try
        {
            var first = await rig.TypesAsync(id);
            var again = await rig.TypesAsync(id);
            var otherContext = await rig.TypesAsync(other);

            first.Split(':')[0].Split(',').Should().Contain("PluginForPool.PoolRecordingAlertSubscriber").And.NotContain(name => name.Contains("Abstract", StringComparison.Ordinal));
            again.Should().Be(first);
            otherContext.Should().NotBe(first);
            constructions.Lines().Should().BeEmpty();

            var reading = rig.ParkedTypesAsync(id);
            await Guarded.For(parking.Entered, "the call to start");
            var ending = rig.Types.CloseAllAsync(CancellationToken.None);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget), "the session end to wait for the running call");
            rig.HostTime.Advance(PoolInstanceHost.ShutdownBudget);
            await Guarded.For(ending, "the session end to stop waiting at the shutdown budget");
            parking.Release();
            var refusal = await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(reading, "the late reader to be refused"));

            refusal.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        }
        finally
        {
            parking.Release();
        }
    }
}
