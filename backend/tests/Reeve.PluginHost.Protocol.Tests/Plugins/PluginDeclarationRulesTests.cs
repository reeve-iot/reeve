using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PluginDeclarationRulesTests
{
    private static readonly string Long = new('x', PoolCallLimits.MaxErrorMessageLength);
    private static readonly string TooLong = new('x', PoolCallLimits.MaxErrorMessageLength + 1);

    private static PluginConfigField Field(string name = "f", IReadOnlyList<PluginConfigFieldOption>? options = null) =>
        new(name, "Field", PluginConfigFieldType.Select, false, false, null, null) { Options = options };

    private static PluginDeclaration WithBlock(BlockTypeDescriptor block) => DeclarationSamples.Of(null, blocks: [block]);

    private static PluginDeclaration WithFactory(PluginFactoryDescriptor factory) => DeclarationSamples.Of(factory);

    private static IReadOnlyList<string> Strings(int count) => DeclarationSamples.Many(count, index => "v" + index);

    private static IReadOnlyDictionary<string, string> Criteria(int count) =>
        DeclarationSamples.Many(count, index => index).ToDictionary(index => "k" + index, index => "v" + index);

    private static readonly int Bound = PluginDeclarationRules.MaxListEntries;

    private static Dictionary<string, (PluginDeclaration Declaration, string Path)> Refused() => new()
    {
        ["blocks"] = (DeclarationSamples.Of(null, blocks: DeclarationSamples.Many(PluginDeclarationRules.MaxBlocks + 1, index => DeclarationSamples.Block("b" + index))), "declared.parts.blocks"),
        ["triggers"] = (DeclarationSamples.Of(null, triggers: DeclarationSamples.Many(PluginDeclarationRules.MaxTriggers + 1, index => DeclarationSamples.Trigger("t" + index))), "declared.parts.triggers"),
        ["subscribers"] = (DeclarationSamples.Of(null, subscribers: DeclarationSamples.Many(PluginDeclarationRules.MaxAlertSubscribers + 1, index => new AlertSubscriberDescriptor("S" + index))), "declared.parts.alertSubscribers"),
        ["inputs"] = (WithBlock(DeclarationSamples.Block(inputs: DeclarationSamples.Many(Bound + 1, index => DeclarationSamples.Port("p" + index)))), "declared.parts.blocks[0].inputs"),
        ["options"] = (WithFactory(DeclarationSamples.Factory(schema: [Field(options: DeclarationSamples.Many(Bound + 1, index => new PluginConfigFieldOption("v" + index, "l")))])), "declared.factory.configurationSchema[0].options"),
        ["hosts"] = (WithFactory(DeclarationSamples.Factory(hosts: Strings(Bound + 1))), "declared.factory.requestedHosts"),
        ["criteria"] = (WithFactory(DeclarationSamples.Factory(matchers: [new PluginDiscoveryMatcher("mdns", Criteria(Bound + 1), null)])), "declared.factory.discoveryMatchers[0].criteria"),
        ["block-description"] = (WithBlock(DeclarationSamples.Block(description: TooLong)), "declared.parts.blocks[0].description"),
        ["factory-description"] = (WithFactory(DeclarationSamples.Factory() with { Description = TooLong }), "declared.factory.description"),
        ["criterion-value"] = (WithFactory(DeclarationSamples.Factory(matchers: [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["a"] = TooLong }, null)])), "declared.factory.discoveryMatchers[0].criteria"),
        ["criterion-key"] = (WithFactory(DeclarationSamples.Factory(matchers: [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { [TooLong] = "a" }, null)])), "declared.factory.discoveryMatchers[0].criteria"),
        ["prefill-value"] = (WithFactory(DeclarationSamples.Factory(matchers: [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string>(), new Dictionary<string, string> { ["a"] = TooLong })])), "declared.factory.discoveryMatchers[0].prefill"),
        ["subscriber-name"] = (DeclarationSamples.Of(null, subscribers: [new AlertSubscriberDescriptor("S"), new AlertSubscriberDescriptor(TooLong)]), "declared.parts.alertSubscribers[1].typeName"),
        ["null-trigger"] = (DeclarationSamples.Of(null, triggers: [DeclarationSamples.Trigger("t0"), null!]), "declared.parts.triggers[1]"),
        ["null-criterion-value"] = (WithFactory(DeclarationSamples.Factory(matchers: [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["a"] = null! }, null)])), "declared.factory.discoveryMatchers[0].criteria"),
        ["null-host"] = (WithFactory(DeclarationSamples.Factory(hosts: ["a", null!])), "declared.factory.requestedHosts[1]"),
        ["null-block"] = (DeclarationSamples.Of(null, blocks: [null!]), "declared.parts.blocks[0]"),
    };

    public static TheoryData<string> RefusedCases => new(Refused().Keys);

    public static TheoryData<string> BoundCases => new(AtBound().Keys);

    [Theory]
    [MemberData(nameof(RefusedCases))]
    public void A_declaration_beyond_a_bound_or_with_a_null_entry_is_refused_with_its_path(string name)
    {
        var (declaration, path) = Refused()[name];

        var refusal = PluginDeclarationRules.Refusal(declaration);

        refusal.Should().NotBeNull().And.StartWith(path);
        refusal.Should().NotContain(TooLong);
    }

    private static Dictionary<string, PluginDeclaration> AtBound() => new()
    {
        ["blocks"] = DeclarationSamples.Of(null, blocks: DeclarationSamples.Many(PluginDeclarationRules.MaxBlocks, index => DeclarationSamples.Block("b" + index))),
        ["triggers"] = DeclarationSamples.Of(null, triggers: DeclarationSamples.Many(PluginDeclarationRules.MaxTriggers, index => DeclarationSamples.Trigger("t" + index))),
        ["subscribers"] = DeclarationSamples.Of(null, subscribers: DeclarationSamples.Many(PluginDeclarationRules.MaxAlertSubscribers, index => new AlertSubscriberDescriptor("S" + index))),
        ["inputs"] = WithBlock(DeclarationSamples.Block(inputs: DeclarationSamples.Many(Bound, index => DeclarationSamples.Port("p" + index)))),
        ["outputs"] = WithBlock(DeclarationSamples.Block(outputs: DeclarationSamples.Many(Bound, index => DeclarationSamples.Port("p" + index)))),
        ["block-configuration"] = WithBlock(DeclarationSamples.Block(configuration: DeclarationSamples.Many(Bound, index => new BlockConfigFieldDescriptor("c" + index, "C", BlockConfigFieldType.String, false, null, null, null)))),
        ["type-parameter-constraints"] = WithBlock(DeclarationSamples.Block(typeParameters: [new BlockTypeParameterDescriptor("T", Strings(Bound))])),
        ["type-parameters"] = WithBlock(DeclarationSamples.Block(typeParameters: DeclarationSamples.Many(Bound, index => new BlockTypeParameterDescriptor("T" + index, [])))),
        ["sub-canvases"] = WithBlock(DeclarationSamples.Block(subCanvases: DeclarationSamples.Many(Bound, index => new BlockSubCanvasDescriptor("S" + index, [], [])))),
        ["sub-canvas-inputs"] = WithBlock(DeclarationSamples.Block(subCanvases: [new BlockSubCanvasDescriptor("S", DeclarationSamples.Many(Bound, index => DeclarationSamples.Port("p" + index)), [])])),
        ["port-allowed-values"] = WithBlock(DeclarationSamples.Block(inputs: [DeclarationSamples.Port() with { AllowedValues = Strings(Bound) }])),
        ["port-scope-variables"] = WithBlock(DeclarationSamples.Block(inputs: [DeclarationSamples.Port() with { ScopeVariables = DeclarationSamples.Many(Bound, index => new BlockScopeVariableDescriptor("v" + index, "T")) }])),
        ["trigger-fields"] = DeclarationSamples.Of(null, triggers: [DeclarationSamples.Trigger(schema: DeclarationSamples.Many(Bound, index => Field("f" + index)))]),
        ["trigger-payload"] = DeclarationSamples.Of(null, triggers: [DeclarationSamples.Trigger(payload: DeclarationSamples.Many(Bound, index => new TriggerPayloadFieldDescriptor("p" + index, "String", "d")))]),
        ["factory-fields"] = WithFactory(DeclarationSamples.Factory(schema: DeclarationSamples.Many(Bound, index => Field("f" + index)))),
        ["options"] = WithFactory(DeclarationSamples.Factory(schema: [Field(options: DeclarationSamples.Many(Bound, index => new PluginConfigFieldOption("v" + index, "l")))])),
        ["matchers"] = WithFactory(DeclarationSamples.Factory(matchers: DeclarationSamples.Many(Bound, index => new PluginDiscoveryMatcher("mdns", new Dictionary<string, string>(), null)))),
        ["criteria"] = WithFactory(DeclarationSamples.Factory(matchers: [new PluginDiscoveryMatcher("mdns", Criteria(Bound), Criteria(Bound))])),
        ["permissions"] = WithFactory(DeclarationSamples.Factory(permissions: Strings(Bound))),
        ["device-types"] = WithFactory(DeclarationSamples.Factory(deviceTypes: Strings(Bound))),
        ["hosts"] = WithFactory(DeclarationSamples.Factory(hosts: Strings(Bound))),
        ["texts"] = EveryTextAtItsBound(),
    };

    private static PluginDeclaration EveryTextAtItsBound()
    {
        var port = new BlockPortDescriptor(Long, Long, Long, true, [Long], [new BlockScopeVariableDescriptor(Long, Long)], false);
        var field = new PluginConfigField(Long, Long, PluginConfigFieldType.Select, false, false, Long, Long) { Options = [new PluginConfigFieldOption(Long, Long)] };
        var factory = new PluginFactoryDescriptor(
            Long, Long, PluginCategory.Input,
            [field],
            [new PluginDiscoveryMatcher(Long, new Dictionary<string, string> { [Long] = Long }, new Dictionary<string, string> { [Long] = Long })],
            [Long], [Long], [Long], false);
        var block = new BlockTypeDescriptor(
            Long, Long, Long, Long,
            [port], [port],
            [new BlockConfigFieldDescriptor(Long, Long, BlockConfigFieldType.String, false, Long, Long, [Long])],
            false, false, Long, false, false, false,
            [new BlockTypeParameterDescriptor(Long, [Long])],
            [new BlockSubCanvasDescriptor(Long, [port], [port])],
            false, false, false, Long);
        var trigger = new TriggerTypeDescriptor(Long, Long, Long, [field], [new TriggerPayloadFieldDescriptor(Long, Long, Long)]);
        return DeclarationSamples.Of(factory, [block], [trigger], [new AlertSubscriberDescriptor(Long)]);
    }

    [Theory]
    [MemberData(nameof(BoundCases))]
    public void A_declaration_at_every_bound_is_no_refusal(string name)
    {
        PluginDeclarationRules.Refusal(AtBound()[name]).Should().BeNull();
    }

    [Fact]
    public void A_declaration_without_a_factory_and_without_parts_is_no_refusal()
    {
        PluginDeclarationRules.Refusal(DeclarationSamples.Of(null)).Should().BeNull();
    }
}
