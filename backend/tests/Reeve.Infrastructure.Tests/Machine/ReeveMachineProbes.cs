#pragma warning disable RWMACHINE001
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Machine;

internal static class ReeveMachineProbes
{
    public const string FlipsAfter = "probe";

    public static IReadOnlyList<WorkflowExpressionNamespace> TrueAfter(TimeProvider clock, TimeSpan after)
    {
        return [new WorkflowExpressionNamespace(
            FlipsAfter, 1, new TrueCheck(), (_, _) => Task.FromResult<IExpressionNamespaceResolver>(new TrueResolver(clock, ReeveMachineWorlds.T0 + after)))];
    }

    private sealed class TrueCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => FlipsAfter;

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, "Boolean");
    }

    private sealed class TrueResolver(TimeProvider clock, DateTimeOffset at) : IExpressionNamespaceResolver
    {
        public string Namespace => FlipsAfter;

        public ResolveResult Resolve(string[] segments) => ResolveResult.Resolved(clock.GetUtcNow() >= at);
    }
}

internal sealed class ChainProbeBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string TypeId = "chain-probe";

    public string BlockTypeId => TypeId;

    public string DisplayName => "Chain probe";

    public string Description => "";

    public string Category => "test";

    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new BlockPortDefinition("Chain", "Chain", PortValueType.String, false)];

    public IWorkflowBlockPlugin Create() => this;

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(
            new Dictionary<string, object?> { ["Chain"] = string.Join(",", ScriptHostServices.TriggerChainOf(context)) });
}
