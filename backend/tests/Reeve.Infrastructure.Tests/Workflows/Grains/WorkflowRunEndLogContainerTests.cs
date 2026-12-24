using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunEndLogContainerTests
{
    private const string PluginBlock = "acme.switch";

    private const string Reason = "The switch did not answer.";

    private static readonly Guid CalleeId = Guid.Parse("77777777-7777-7777-7777-777777777701");

    private static readonly Guid CalleeVersion = Guid.Parse("88888888-8888-8888-8888-888888888801");

    private static GraphStep Failing => new("plugin", PluginBlock);

    private static (WorkflowDefinition Graph, ReeveMachineWorldOptions Options) Placed(string place)
    {
        var options = new ReeveMachineWorldOptions { ExtraBlocks = [new OfflinePluginBlock()] };
        var graph = place switch
        {
            "top" => MachineGraphs.Chain(Failing),
            "loop" => MachineGraphs.Chain(MachineGraphs.ForLoop("loop", 2, MachineGraphs.Body(Failing))),
            "branch" => MachineGraphs.Chain(MachineGraphs.IfElse("if", true, MachineGraphs.Body(Failing), MachineGraphs.Body())),
            "call" => MachineGraphs.Chain(new GraphStep("call", "SubWorkflow")
            {
                Config = new Dictionary<string, object?> { ["WorkflowId"] = CalleeId.ToString("D") },
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(place), place, null),
        };
        return place == "call"
            ? (graph, options with { Callees = [new ReeveMachineCallee(CalleeId, CalleeVersion, MachineGraphs.Chain(Failing))] })
            : (graph, options);
    }

    [Theory]
    [InlineData("top")]
    [InlineData("loop")]
    [InlineData("branch")]
    [InlineData("call")]
    public async Task A_plugin_block_that_fails_on_an_offline_device_is_a_warning_wherever_it_runs(string place)
    {
        var (graph, options) = Placed(place);
        var run = await new MachineReferenceDriver(ReeveMachineWorlds.Build(graph, new ReeveMachineEffects(), options))
            .RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var logger = new RecordingEndLogger();

        WorkflowRunEndLog.Write(logger, new MachineRunCommitted(FailedRow(), run.Events, 0, true));

        run.Outcome.Should().BeOfType<MachineOutcome.Failed>();
        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Exception.Should().BeNull();
        entry.Message.Should().Contain(Reason);
    }

    private static MachineRunRow FailedRow() => new(
        ReeveMachineWorlds.ExecutionId, Guid.NewGuid(), MachineRunState.Finished, null, MachineRunOutcome.Failed, 1, 0, 1,
        ReeveMachineWorlds.Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true,
        ReeveMachineWorlds.T0, ReeveMachineWorlds.T0, ReeveMachineWorlds.T0);

    private sealed class OfflinePluginBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => PluginBlock;
        public string DisplayName => PluginBlock;
        public string Description => string.Empty;
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            throw new PooledBlockCodedException(WorkflowDeviceTargetCodes.DeviceOffline, Reason);
    }

    private sealed class RecordingEndLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
