using Reeve.PluginPackaging.Loading;
using AwesomeAssertions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class PoolPartialTypeLoadTests
{
    private const string PartialTypeLoad = "PluginWithPartialTypeLoad";
    private const string NoneLoad = "PluginWithPartialTypeLoad.NoneLoad";
    private const string PartialLoadMessage = "partial type load: 1 type(s) could not be loaded";

    [Fact]
    public void An_assembly_with_one_unloadable_type_is_described_with_the_types_that_loaded()
    {
        var logs = new RecordingLoggerFactory();

        var descriptor = new PluginTypeDescriber(logs.CreateLogger("describe"))
            .Describe(PoolFixtureAssemblies.PathOf(PartialTypeLoad), "partial-type-load");

        descriptor.PluginTypeId.Should().Be("partial-type-load");
        descriptor.Parts.AlertSubscribers.Should().ContainSingle().Which.TypeName.Should().EndWith("PartialTypeLoadAlertSubscriber");
        descriptor.Parts.Triggers.Should().BeEmpty();
        logs.Entries.Should().ContainSingle(entry => entry.Message.Contains(PartialLoadMessage));
    }

    [Fact]
    public async Task An_instance_of_an_assembly_with_one_unloadable_type_is_created()
    {
        await using var rig = await PoolRig.StartAsync();
        var request = rig.CreateRequest(Guid.NewGuid());
        request = request with
        {
            Grant = request.Grant with { PluginTypeId = "partial-type-load", AssemblyPath = PoolFixtureAssemblies.PathOf(PartialTypeLoad) },
        };

        await Guarded.For(rig.CreateAsync(request), "the create");

        rig.Logs.Entries.Should().ContainSingle(entry => entry.Message.Contains(PartialLoadMessage));
    }

    [Fact]
    public void An_assembly_none_of_whose_types_load_is_refused_assembly_not_loadable()
    {
        var refusal = Assert.Throws<PoolCallException>(() => PoolLoadFailures.Translate(() => new PluginTypeDescriber()
            .Describe(PoolFixtureAssemblies.PathOf(NoneLoad), "anything")));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refusal.Message.Should().Contain("has types that cannot be loaded");
    }
}
