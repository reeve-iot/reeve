using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.ActionFlows;

namespace Reeve.Mobile.Tests;

public sealed class ActionFlowCatalogTests
{
    private static readonly ClientValueFulfillerRegistry Supported =
        new([new ScriptedFulfiller(ActionFlowTestData.Kind)]);

    [Fact]
    public void Only_flows_whose_capability_the_app_supports_are_listed()
    {
        var instance = ActionFlowTestData.Instance(
            "Matter",
            true,
            ActionFlowTestData.Flow("phone", "Use this phone", ActionFlowTestData.Kind),
            ActionFlowTestData.Flow("code", "Use a sharing code", null),
            ActionFlowTestData.Flow("future", "Something new", "camera.qr-scan"));

        var entries = ActionFlowCatalog.Derive([instance], Supported);

        var entry = entries.Should().ContainSingle().Subject;
        entry.ActionId.Should().Be("phone");
        entry.InstanceId.Should().Be(instance.Id);
        entry.Label.Should().Be("Use this phone");
    }

    [Fact]
    public void Disabled_instances_and_actions_that_are_not_flows_are_not_listed()
    {
        var disabled = ActionFlowTestData.Instance(
            "Off", false, ActionFlowTestData.Flow("phone", "Use this phone", ActionFlowTestData.Kind));
        var notAFlow = ActionFlowTestData.Instance(
            "Notifier",
            true,
            new PluginInstanceActionDescriptor(
                PluginInstanceActionKind.TestNotification, "Test", [], "phone") { RequiredClientCapability = ActionFlowTestData.Kind });

        ActionFlowCatalog.Derive([disabled, notAFlow], Supported).Should().BeEmpty();
    }

    [Fact]
    public void An_app_with_no_fulfillers_lists_nothing()
    {
        var instance = ActionFlowTestData.Instance(
            "Matter", true, ActionFlowTestData.Flow("phone", "Use this phone", ActionFlowTestData.Kind));

        ActionFlowCatalog.Derive([instance], new ClientValueFulfillerRegistry([])).Should().BeEmpty();
    }
}
