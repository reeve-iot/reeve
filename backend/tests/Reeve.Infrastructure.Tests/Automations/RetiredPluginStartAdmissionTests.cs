using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using Xunit;
using static Reeve.Tests.Shared.TestBlockRetirements;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class RetiredPluginStartAdmissionTests
{
    private const string Plugin = "acme.notify";
    private readonly Guid _versionId = Guid.NewGuid();
    private readonly IRetiringBlocksStartGate _retiring = Substitute.For<IRetiringBlocksStartGate>();

    public RetiredPluginStartAdmissionTests() =>
        _retiring.RetiringPluginReachedAsync(_versionId, Arg.Any<CancellationToken>()).Returns(Plugin);

    [Theory]
    [InlineData(WorkflowStartKind.Manual)]
    [InlineData(WorkflowStartKind.Trigger)]
    public async Task A_new_start_of_a_version_that_reaches_a_retiring_block_is_refused_naming_the_plugin(WorkflowStartKind kind)
    {
        var decision = await Admission().DecideAsync(new WorkflowStartRequest(Guid.NewGuid(), _versionId, kind), CancellationToken.None);

        decision.IsAdmitted.Should().BeFalse();
        decision.Code.Should().Be(NativeBlockRetirements.RefusedStartCode);
        decision.Message.Should().Contain(Plugin, "the operator must see which uninstalled plugin stops the workflow");
    }

    [Fact]
    public async Task A_sub_workflow_start_is_admitted_because_its_root_run_was_admitted_before()
    {
        var decision = await Admission().DecideAsync(
            new WorkflowStartRequest(Guid.NewGuid(), _versionId, WorkflowStartKind.SubWorkflow), CancellationToken.None);

        decision.IsAdmitted.Should().BeTrue();
        await _retiring.DidNotReceiveWithAnyArgs().RetiringPluginReachedAsync(default, default);
    }

    [Fact]
    public async Task A_start_that_reaches_no_retiring_block_is_admitted()
    {
        var decision = await Admission().DecideAsync(
            new WorkflowStartRequest(Guid.NewGuid(), Guid.NewGuid(), WorkflowStartKind.Manual), CancellationToken.None);

        decision.IsAdmitted.Should().BeTrue();
    }

    [Fact]
    public async Task The_retirement_gate_asks_nothing_of_the_database_while_no_plugin_is_retiring()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        var retirements = Create(RegistryOwning(Plugin, "acme.notify.send"), TestPluginRuntimeRecords.Create(), new ScriptedLiveRuns([]));
        var gate = new RetiringBlocksStartGate(scopes, retirements);

        (await gate.RetiringPluginReachedAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();

        scopes.DidNotReceiveWithAnyArgs().CreateScope();
    }

    private ReeveWorkflowStartAdmission Admission()
    {
        var enabled = Substitute.For<IWorkflowEnabledGate>();
        enabled.IsEnabledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        var scripting = Substitute.For<IWorkflowScriptingStartGate>();
        scripting.HoldsSwitchedOffBlockAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);
        _retiring.RetiringPluginReachedAsync(Arg.Is<Guid>(id => id != _versionId), Arg.Any<CancellationToken>()).Returns((string?)null);
        return new ReeveWorkflowStartAdmission(enabled, scripting, _retiring);
    }
}
