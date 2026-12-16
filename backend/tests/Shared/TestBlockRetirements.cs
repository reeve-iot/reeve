using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Tests.Shared;

internal static class TestBlockRetirements
{
    internal static NativeBlockRetirements Create(
        WorkflowBlockRegistry registry,
        PluginRuntimeRecords records,
        ILiveRunsUsingBlocks liveRuns,
        TimeProvider? time = null,
        NativeBootLedger? ledger = null,
        PluginTypeActivationGate? gate = null,
        TimeSpan? actionTimeBudget = null)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        return new NativeBlockRetirements(
            registry, ledger ?? new NativeBootLedger(), records, gate ?? new PluginTypeActivationGate(), liveRuns,
            time ?? TimeProvider.System, lifetime, NullLogger<NativeBlockRetirements>.Instance, actionTimeBudget);
    }

    internal static WorkflowBlockRegistry RegistryOwning(string owner, params string[] blockTypeIds) =>
        new([], [new Registration(blockTypeIds.Select(id => (IWorkflowBlockFactory)new ScopedBlock(id, owner)).ToArray())], true, NullLogger.Instance);

    internal static LiveBlockRun Run(string workflowName) =>
        new(Guid.NewGuid(), Guid.NewGuid(), workflowName, WorkflowExecutionStateStatus.Running);

    internal sealed class WaitAlreadySpent : TimeProvider
    {
        private readonly DateTimeOffset _start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        private int _reads;

        public override DateTimeOffset GetUtcNow() =>
            Interlocked.Increment(ref _reads) == 1 ? _start : _start + NativeBlockRetirements.MaximumWaitBudget;
    }

    internal sealed class ScriptedLiveRuns(params IReadOnlyList<LiveBlockRun>[] answers) : ILiveRunsUsingBlocks
    {
        private readonly ConcurrentQueue<IReadOnlyList<LiveBlockRun>> _answers = new(answers);
        private IReadOnlyList<LiveBlockRun> _last = answers.Length > 0 ? answers[^1] : [];

        public Exception? Fault { get; set; }

        public TaskCompletionSource? Gate { get; set; }

        public ConcurrentBag<IReadOnlyCollection<string>> Asked { get; } = [];

        public SemaphoreSlim Called { get; } = new(0);

        public async Task<IReadOnlyList<LiveBlockRun>> ListAsync(IReadOnlyCollection<string> blockTypeIds, CancellationToken cancellationToken)
        {
            Asked.Add(blockTypeIds);
            Called.Release();
            if (Gate is { } gate)
                await gate.Task.WaitAsync(cancellationToken);
            if (Fault is { } fault)
                throw fault;
            if (_answers.TryDequeue(out var answer))
                _last = answer;
            return _last;
        }
    }

    private sealed class Registration(params IWorkflowBlockFactory[] factories) : IWorkflowBlockRegistration
    {
        public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => factories;
    }

    private sealed class ScopedBlock(string id, string owner) : IPluginScopedBlockFactory
    {
        public string BlockTypeId { get; } = id;
        public string OwnerPluginTypeId { get; } = owner;
        public PluginManifestPermissions RequestedFallback => PluginManifestPermissions.Empty;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }
}
