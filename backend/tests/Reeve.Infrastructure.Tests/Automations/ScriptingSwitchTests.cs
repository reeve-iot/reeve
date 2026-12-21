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
    public void The_built_in_blocks_hold_no_script_block()
    {
        new BuiltInWorkflowBlocks(TimeProvider.System).GetWorkflowBlockFactories().Should().NotBeEmpty()
            .And.NotContain(factory => WorkflowScriptingSwitch.IsScriptBlockId(factory.BlockTypeId));
    }

    [Fact]
    public void A_host_block_cannot_take_the_script_block_id()
    {
        var build = () => new WorkflowBlockRegistry([new HostScriptIdFactory()], [], true);

        build.Should().Throw<InvalidOperationException>().WithMessage($"*'{WorkflowScriptingSwitch.ScriptPluginTypeId}'*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_a_privileged_block_of_the_plugin_csharp_script_takes_the_script_block_id_and_only_while_scripting_is_on(bool scriptingOn)
    {
        var registry = new WorkflowBlockRegistry([new ScriptIdFactory(), new ScriptPluginBlockFactory()], [], scriptingOn);

        if (scriptingOn)
            registry.OwnerOf(WorkflowScriptingSwitch.ScriptBlockTypeId).Should().Be(WorkflowScriptingSwitch.ScriptPluginTypeId);
        else
            registry.Find(WorkflowScriptingSwitch.ScriptBlockTypeId).Should().BeNull();
    }

    [Fact]
    public void A_script_node_counts_as_privileged_while_no_plugin_provides_the_block()
    {
        var registry = new WorkflowBlockRegistry([], [new BuiltInWorkflowBlocks(TimeProvider.System)], true);

        registry.ContainsPrivilegedBlock(Definition("GetDevices", "CSharpScript")).Should().BeTrue();
        registry.FindPrivilegedBlockTypeIds(Definition("GetDevices", "CSharpScript")).Should().BeEquivalentTo(["CSharpScript"]);
        registry.ContainsPrivilegedBlock(Definition("GetDevices")).Should().BeFalse();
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
        gate.JudgeAsync(versionId, Arg.Any<CancellationToken>()).Returns(ScriptBlockStart.SwitchedOff);
        var admission = new ReeveWorkflowStartAdmission(EnabledGate(), gate, NothingRetiring());

        var decision = await admission.DecideAsync(new WorkflowStartRequest(workflowId, versionId, WorkflowStartKind.Trigger), CancellationToken.None);

        decision.IsAdmitted.Should().BeFalse();
        decision.Code.Should().Be(WorkflowScriptingSwitch.RefusedStartCode);
    }

    [Theory]
    [InlineData(WorkflowStartKind.Manual)]
    [InlineData(WorkflowStartKind.Trigger)]
    [InlineData(WorkflowStartKind.SubWorkflow)]
    public async Task A_start_of_a_version_that_holds_a_script_block_no_plugin_provides_is_refused_naming_the_plugin(WorkflowStartKind kind)
    {
        var gate = Substitute.For<IWorkflowScriptingStartGate>();
        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        gate.JudgeAsync(versionId, Arg.Any<CancellationToken>()).Returns(ScriptBlockStart.PluginMissing);
        var admission = new ReeveWorkflowStartAdmission(EnabledGate(), gate, NothingRetiring());

        var decision = await admission.DecideAsync(new WorkflowStartRequest(workflowId, versionId, kind), CancellationToken.None);

        decision.IsAdmitted.Should().BeFalse();
        decision.Code.Should().Be(WorkflowScriptingSwitch.PluginMissingStartCode);
        decision.Message.Should().Contain(workflowId.ToString()).And.Contain("csharp-script plugin").And.Contain("plugin catalogue");
    }

    [Fact]
    public async Task A_start_of_a_version_without_such_a_block_is_admitted()
    {
        var gate = Substitute.For<IWorkflowScriptingStartGate>();
        gate.JudgeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ScriptBlockStart.Runs);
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
        await gate.DidNotReceiveWithAnyArgs().JudgeAsync(default, default);
    }

    [Fact]
    public async Task The_start_gate_asks_nothing_of_the_database_while_scripting_is_on_and_the_plugin_provides_the_block()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        var gate = new WorkflowScriptingStartGate(scopes, On, ScriptPluginBlockFactory.RegistryWith(),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(), NullLogger<WorkflowScriptingStartGate>.Instance);

        (await gate.JudgeAsync(Guid.NewGuid(), CancellationToken.None)).Should().Be(ScriptBlockStart.Runs);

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

    private sealed class HostScriptIdFactory : ReeveWorkflow.Abstractions.IWorkflowBlockFactory
    {
        public string BlockTypeId => "CSharpScript";
        public string DisplayName => "Script";
        public string Description => string.Empty;
        public string Category => "Test";
        public bool IsPrivileged => true;
        public IReadOnlyCollection<ReeveWorkflow.Abstractions.BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<ReeveWorkflow.Abstractions.BlockPortDefinition> Outputs => [];
        public ReeveWorkflow.Abstractions.IWorkflowBlockPlugin Create() => Substitute.For<ReeveWorkflow.Abstractions.IWorkflowBlockPlugin>();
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
