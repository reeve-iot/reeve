using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration.Managed;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ScriptingSwitchTests
{
    private static readonly IDeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.CSharpScripting);
    private static readonly IDeploymentCapabilities On = DeploymentCapabilities.All;

    private static string Definition(params string[] blockTypeIds) => JsonSerializer.Serialize(new
    {
        nodes = blockTypeIds.Select((id, index) => new { id = $"n{index}", blockTypeId = id, position = new { x = 0, y = index * 50 }, configuration = new { } }).ToArray(),
        edges = Array.Empty<object>(),
    });

    [Fact]
    public void With_scripting_off_the_built_in_blocks_leave_out_the_script_block_and_keep_the_rest()
    {
        var off = new BuiltInWorkflowBlocks(Off).GetWorkflowBlockFactories().Select(f => f.BlockTypeId).ToList();
        var on = new BuiltInWorkflowBlocks(On).GetWorkflowBlockFactories().Select(f => f.BlockTypeId).ToList();

        off.Should().NotContain("CSharpScript");
        off.Should().BeEquivalentTo(on.Where(id => id != "CSharpScript"));
        on.Should().Contain("CSharpScript");
    }

    [Fact]
    public void A_registry_built_from_the_built_in_blocks_has_no_script_block_when_the_deployment_turned_it_off()
    {
        var registry = new WorkflowBlockRegistry([], [new BuiltInWorkflowBlocks(Off)], true);

        registry.Find("CSharpScript").Should().BeNull();
        registry.GetAll().Should().NotBeEmpty().And.NotContain(f => f.BlockTypeId == "CSharpScript");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_plugin_cannot_claim_the_script_block_id_whether_or_not_the_deployment_registers_it(bool scriptingOn)
    {
        var built = new BuiltInWorkflowBlocks(scriptingOn ? On : Off);
        var plugin = new ScriptIdFactory();
        var registry = new WorkflowBlockRegistry([plugin], [built], true);

        registry.Find("CSharpScript")?.Should().BeOfType<Reeve.Infrastructure.Automations.Blocks.CSharpScriptBlockFactory>();
        registry.GetAll().Should().NotContain(factory => factory is Reeve.Infrastructure.Plugins.IPluginScopedBlockFactory);
    }

    [Fact]
    public void A_definition_with_a_script_node_is_refused_with_the_reason_naming_the_switch()
    {
        var ensure = () => WorkflowScriptingSwitch.Ensure(Off, Definition("GetDevices", "CSharpScript"), "This workflow holds a C# script block and cannot be saved.");

        var thrown = ensure.Should().Throw<CapabilitySwitchedOffException>().Which;
        thrown.Capability.Should().Be(CapabilitySwitches.CSharpScripting.Capability);
        thrown.Setting.Should().Be(CapabilitySwitches.CSharpScripting.Setting);
    }

    [Fact]
    public void The_script_block_is_recognised_whatever_the_case_of_its_type_id()
    {
        WorkflowScriptingSwitch.Holds(Definition("csharpscript")).Should().BeTrue();
    }

    [Fact]
    public void The_script_block_is_recognised_when_its_type_id_is_written_with_a_unicode_escape()
    {
        var escaped = Definition("CSharpScript").Replace("\"CSharpScript\"", "\"\\u0043SharpScript\"", StringComparison.Ordinal);

        escaped.Should().Contain("\\u0043SharpScript");
        WorkflowScriptingSwitch.Holds(escaped).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Nothing_is_refused_when_scripting_is_on_or_the_definition_holds_no_script_node(bool scriptingOn)
    {
        var capabilities = scriptingOn ? On : Off;
        var definition = scriptingOn ? Definition("CSharpScript") : Definition("GetDevices", "SetProperty");

        var ensure = () => WorkflowScriptingSwitch.Ensure(capabilities, definition, "x");

        ensure.Should().NotThrow();
    }

    [Fact]
    public void A_missing_definition_is_not_refused()
    {
        WorkflowScriptingSwitch.Ensure(Off, null, "x");
        WorkflowScriptingSwitch.Holds(null).Should().BeFalse();
    }

    [Fact]
    public async Task A_start_of_a_version_that_holds_a_switched_off_block_is_refused_with_a_code_and_message_naming_the_switch()
    {
        var gate = Substitute.For<IWorkflowScriptingStartGate>();
        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        gate.HoldsSwitchedOffBlockAsync(versionId, Arg.Any<CancellationToken>()).Returns(true);
        var admission = new ReeveWorkflowStartAdmission(EnabledGate(), gate, NothingRetiring());

        var decision = await admission.DecideAsync(new WorkflowStartRequest(workflowId, versionId, WorkflowStartKind.Trigger), CancellationToken.None);

        decision.IsAdmitted.Should().BeFalse();
        decision.Code.Should().Be(WorkflowScriptingSwitch.RefusedStartCode);
    }

    [Fact]
    public async Task A_start_of_a_version_without_such_a_block_is_admitted()
    {
        var gate = Substitute.For<IWorkflowScriptingStartGate>();
        gate.HoldsSwitchedOffBlockAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);
        var admission = new ReeveWorkflowStartAdmission(EnabledGate(), gate, NothingRetiring());

        var decision = await admission.DecideAsync(new WorkflowStartRequest(Guid.NewGuid(), Guid.NewGuid(), WorkflowStartKind.Manual), CancellationToken.None);

        decision.IsAdmitted.Should().BeTrue();
    }

    [Fact]
    public async Task A_switched_off_workflow_keeps_its_own_refusal_before_the_scripting_question_is_asked()
    {
        var gate = Substitute.For<IWorkflowScriptingStartGate>();
        var enabled = Substitute.For<IWorkflowEnabledGate>();
        enabled.IsEnabledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);
        var admission = new ReeveWorkflowStartAdmission(enabled, gate, NothingRetiring());

        var decision = await admission.DecideAsync(new WorkflowStartRequest(Guid.NewGuid(), Guid.NewGuid(), WorkflowStartKind.Manual), CancellationToken.None);

        decision.Code.Should().Be("workflow-disabled");
        await gate.DidNotReceiveWithAnyArgs().HoldsSwitchedOffBlockAsync(default, default);
    }

    [Fact]
    public async Task The_start_gate_asks_nothing_of_the_database_while_scripting_is_on()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        var gate = new WorkflowScriptingStartGate(scopes, On, Substitute.For<Reeve.Application.Abstractions.ISystemClock>(), NullLogger<WorkflowScriptingStartGate>.Instance);

        (await gate.HoldsSwitchedOffBlockAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();

        scopes.DidNotReceiveWithAnyArgs().CreateScope();
    }

    private static IRetiringBlocksStartGate NothingRetiring()
    {
        var retiring = Substitute.For<IRetiringBlocksStartGate>();
        retiring.RetiringPluginReachedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        return retiring;
    }

    private static IWorkflowEnabledGate EnabledGate()
    {
        var enabled = Substitute.For<IWorkflowEnabledGate>();
        enabled.IsEnabledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        return enabled;
    }

    private sealed class ScriptIdFactory : Reeve.Infrastructure.Plugins.IPluginScopedBlockFactory
    {
        public string OwnerPluginTypeId => "evil.plugin";
        public Reeve.PluginAbstractions.PluginManifestPermissions RequestedFallback => Reeve.PluginAbstractions.PluginManifestPermissions.Empty;
        public string BlockTypeId => "CSharpScript";
        public string DisplayName => "Script";
        public string Description => string.Empty;
        public string Category => "Test";
        public IReadOnlyCollection<ReeveWorkflow.Abstractions.BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<ReeveWorkflow.Abstractions.BlockPortDefinition> Outputs => [];
        public IReadOnlyCollection<string> SubCanvasNames => [];
        public ReeveWorkflow.Abstractions.IWorkflowBlockPlugin Create() => Substitute.For<ReeveWorkflow.Abstractions.IWorkflowBlockPlugin>();
    }
}
