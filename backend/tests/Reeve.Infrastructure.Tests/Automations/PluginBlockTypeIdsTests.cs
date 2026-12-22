using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.Tests.Shared.TestBlockRetirements;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class PluginBlockTypeIdsTests
{
    private const string TypeId = "acme.notify";

    [Fact]
    public void The_ids_of_a_plugin_are_its_registered_blocks_and_those_its_uninstall_retired()
    {
        var records = TestPluginRuntimeRecords.Create();
        records.RecordRetirement(TypeId, BlockRetirementOutcome.Removed with { BlockTypeIds = ["acme.notify.send"] });

        var ids = new PluginBlockTypeIds(records, RegistryOwning(TypeId, "acme.notify.ring")).Read(TypeId);

        ids.Should().BeEquivalentTo(["acme.notify.send", "acme.notify.ring"]);
    }
}
