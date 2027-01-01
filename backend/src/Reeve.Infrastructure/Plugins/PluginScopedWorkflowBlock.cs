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

internal sealed class PluginBlockExpressionRefusal : IWorkflowBlockExpressions
{
    public static readonly PluginBlockExpressionRefusal Instance = new();
    private PluginBlockExpressionRefusal() { }

    public object? Evaluate(string input, IReadOnlyDictionary<string, object?> variables) => throw Refusal();

    public WorkflowExpressionReads ReadsOf(string input) => throw Refusal();

    private static InvalidOperationException Refusal() =>
        new("A plugin block evaluates no engine expression: it receives its inputs as values.");
}
