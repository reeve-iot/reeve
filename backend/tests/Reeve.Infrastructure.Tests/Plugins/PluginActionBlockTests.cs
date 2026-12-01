using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginActionBlockTests
{
    public static TheoryData<string, Func<ActionBlockFactory, ActionBlockFactory>, string> ControlFlowDeclarations => new()
    {
        { "sub-canvas", f => f with { SubCanvases = ["body"] }, "declares sub-canvases (body)" },
        { "container", f => f with { DrivesSubCanvases = true }, "OnlyDrivesItsSubCanvases" },
        { "declared outputs", f => f with { DeclaredOutputs = true }, "SupportsDeclaredOutputs" },
        { "collected outputs", f => f with { CollectsDeclaredOutputs = true }, "DeclaredOutputsCollect" },
        { "dynamic ports", f => f with { DynamicPorts = true }, "HasDynamicPorts" },
        { "ports resolved elsewhere", f => f with { ResolvedElsewhere = true }, "PortsAreResolvedElsewhere" },
        { "runs a workflow", f => f with { RunsFrom = "workflowId" }, "runs another workflow" },
        { "suspends", f => f with { Suspends = true }, "CanSuspend" },
        { "generic ports", f => f with { Generic = [new WorkflowTypeParameter("T")] }, "TypeParameters T" },
        { "expression input", f => f with { In = [Port("When", "Expression<Boolean>")] }, "port 'When' of expression type" },
        { "expression collection", f => f with { In = [Port("Each", "Collection<Expression<String>>")] }, "port 'Each' of expression type" },
        { "expression output", f => f with { Out = [Port("Later", "Expression<String>")] }, "port 'Later' of expression type" },
        {
            "scope variables",
            f => f with { In = [Port("Text", "String") with { ScopeVariables = [new ExpressionScopeVariable("item", "String")] }] },
            "expression scope variables on port 'Text'"
        },
    };

    [Theory]
    [MemberData(nameof(ControlFlowDeclarations))]
    public void A_plugin_block_that_controls_flow_is_refused_with_the_reason(
        string _, Func<ActionBlockFactory, ActionBlockFactory> declare, string reason)
    {
        var factory = declare(new ActionBlockFactory());

        var act = () => PluginActionBlock.Read(factory, TestTypeRegistry.Create());

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("'acme.action' is not an action block").And.Contain(reason);
    }

    [Fact]
    public void A_refusal_names_every_rule_the_block_breaks()
    {
        var factory = new ActionBlockFactory { SubCanvases = ["body"], Suspends = true };

        var act = () => PluginActionBlock.Read(factory, TestTypeRegistry.Create());

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("sub-canvases").And.Contain("CanSuspend");
    }

    [Fact]
    public void An_action_block_with_fixed_ports_configuration_secrets_and_flags_is_read()
    {
        var factory = new ActionBlockFactory
        {
            In = [Port("Headers", "Map<String,String>") with { SecretValues = true }, Port("Count", "Int")],
            Out = [Port("Status", "Int"), Port("Lines", "Collection<String>")],
            Config = [new BlockConfigFieldDefinition("mode", "Mode", ConfigFieldType.String, Required: false) { AllowedValues = ["a", "b"] }],
            Idempotent = true,
            Privileged = true,
        };

        var shape = PluginActionBlock.Read(factory, TestTypeRegistry.Create());

        shape.BlockTypeId.Should().Be("acme.action");
        shape.Inputs.Select(p => p.Name).Should().Equal("Headers", "Count");
        shape.SubCanvasNames.Should().BeEmpty();
    }

    [Fact]
    public void An_action_block_still_answers_to_the_librarys_own_declaration_rules()
    {
        var factory = new ActionBlockFactory { In = [Port("Value", "$T")] };

        var act = () => PluginActionBlock.Read(factory, TestTypeRegistry.Create());

        act.Should().Throw<Exception>().Which.Message.Should().NotContain("not an action block");
    }

    private static BlockPortDefinition Port(string name, string type) =>
        new(name, name, PortValueType.OfDeclaration(type), IsRequired: false);

    public sealed record ActionBlockFactory : IWorkflowBlockFactory
    {
        public IReadOnlyCollection<BlockPortDefinition> In { get; init; } = [];
        public IReadOnlyCollection<BlockPortDefinition> Out { get; init; } = [];
        public IReadOnlyCollection<BlockConfigFieldDefinition> Config { get; init; } = [];
        public IReadOnlyCollection<string> SubCanvases { get; init; } = [];
        public bool DrivesSubCanvases { get; init; }
        public bool DeclaredOutputs { get; init; }
        public bool CollectsDeclaredOutputs { get; init; }
        public bool DynamicPorts { get; init; }
        public bool ResolvedElsewhere { get; init; }
        public string? RunsFrom { get; init; }
        public bool Suspends { get; init; }
        public IReadOnlyList<WorkflowTypeParameter> Generic { get; init; } = [];
        public bool Idempotent { get; init; }
        public bool Privileged { get; init; }

        public string BlockTypeId => "acme.action";
        public string DisplayName => "Acme action";
        public string Description => "Test";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => In;
        public IReadOnlyCollection<BlockPortDefinition> Outputs => Out;
        public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => Config;
        public IReadOnlyCollection<string> SubCanvasNames => SubCanvases;
        public bool OnlyDrivesItsSubCanvases => DrivesSubCanvases;
        public bool SupportsDeclaredOutputs => DeclaredOutputs;
        public bool DeclaredOutputsCollect => CollectsDeclaredOutputs;
        public bool HasDynamicPorts => DynamicPorts;
        public bool PortsAreResolvedElsewhere => ResolvedElsewhere;
        public string? RunsWorkflowFrom => RunsFrom;
        public bool CanSuspend => Suspends;
        public IReadOnlyList<WorkflowTypeParameter> TypeParameters => Generic;
        public bool IsIdempotent => Idempotent;
        public bool IsPrivileged => Privileged;
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }
}
