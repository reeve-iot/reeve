using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins;

internal interface IPluginScopedBlockFactory : IWorkflowBlockFactory
{
    string OwnerPluginTypeId { get; }

    PluginManifestPermissions RequestedFallback { get; }
}

internal static class PluginBlockSource
{
    public static string Of(string pluginTypeId, string? version) =>
        version is null ? pluginTypeId : $"{pluginTypeId}@{version}";
}

internal sealed class DenyAllBlockServiceProvider : IServiceProvider
{
    public static readonly DenyAllBlockServiceProvider Instance = new();
    private DenyAllBlockServiceProvider() { }
    public object? GetService(Type serviceType) => null;
}

internal sealed class PluginBlockSubCanvasRefusal : ISubCanvasExecutor
{
    public static readonly PluginBlockSubCanvasRefusal Instance = new();
    private PluginBlockSubCanvasRefusal() { }

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        string subCanvasName, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken)
        => Task.FromException<IReadOnlyDictionary<string, object?>>(Refused());

    public Task<SubCanvasResult> TryExecuteAsync(
        string subCanvasName, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken)
        => Task.FromException<SubCanvasResult>(Refused());

    private static InvalidOperationException Refused() =>
        new("A plugin block runs no sub-canvas: sub-canvases belong to the host's built-in control-flow blocks.");
}

internal sealed class PluginBlockExpressionRefusal : IWorkflowBlockExpressions
{
    public static readonly PluginBlockExpressionRefusal Instance = new();
    private PluginBlockExpressionRefusal() { }

    public object? Evaluate(string input, IReadOnlyDictionary<string, object?> variables) =>
        throw new InvalidOperationException(
            "A plugin block evaluates no engine expression: it receives its inputs as values.");
}
