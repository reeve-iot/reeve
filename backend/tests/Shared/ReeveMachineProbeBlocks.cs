using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Tests.Shared;

internal sealed class UserProbeBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string TypeId = "user-probe";

    public string BlockTypeId => TypeId;

    public string DisplayName => "User probe";

    public string Description => "";

    public string Category => "test";

    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new BlockPortDefinition("UserId", "UserId", PortValueType.String, false)];

    public IWorkflowBlockPlugin Create() => this;

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["UserId"] = context.UserId.ToString("D") });
}

internal sealed class HelperTrueFrom(TimeProvider clock, TimeSpan after) : IHelperResolver
{
    public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
            paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String")));

    public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(
            paths.ToDictionary(path => path, _ => (object?)(clock.GetUtcNow() >= ReeveMachineWorlds.T0 + after ? "hv" : "no")));
}
