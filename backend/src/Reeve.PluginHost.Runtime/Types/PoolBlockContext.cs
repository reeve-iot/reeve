using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Types;

internal static class PoolBlockContext
{
    public static WorkflowBlockContext Build(PoolTypeScope scope, BlockExecuteRequest request, CancellationToken cancellationToken) =>
        new()
        {
            ExecutionId = request.ExecutionId,
            UserId = request.UserId,
            NodeId = request.NodeId,
            DeclaredOutputs = request.DeclaredOutputs,
            Logger = scope.HostServices.Logger,
            HostServices = new PoolBlockHostServices(scope.HostServices, new PoolScriptHostServices(scope, request, cancellationToken), request),
            Services = DenyAllServiceProvider.Instance,
            Types = new Dictionary<string, ClosedPortType>(),
            Expressions = ExpressionRefusal.Instance,
            SubCanvasExecutor = SubCanvasRefusal.Instance,
            Secrets = new PoolBlockSecrets(scope, request.RevealHandle),
        };
}

internal sealed class PoolBlockHostServices(PoolHostServices inner, IScriptHostServices script, BlockExecuteRequest request) : IWorkflowHostServices
{
    public PoolHostServices Inner => inner;

    public BlockExecuteRequest Request => request;

    public IReadOnlyCollection<string> GrantedPermissions => inner.GrantedPermissions;

    public T? TryGet<T>()
        where T : class =>
        typeof(T) == typeof(IScriptHostServices)
            ? inner.GrantedPermissions.Contains(PluginPermissions.WorkflowsScriptHost, StringComparer.Ordinal) ? (T)script : null
            : inner.TryGet<T>();

    public bool Has<T>()
        where T : class => TryGet<T>() is not null;
}

internal sealed class PoolBlockSecrets(PoolTypeScope scope, Guid? revealHandle) : IWorkflowBlockSecrets
{
    private readonly SemaphoreSlim oneAtATime = new(1, 1);

    public async ValueTask<IReadOnlyDictionary<string, string>> RevealAsync(
        string input, IReadOnlyDictionary<string, string> value, CancellationToken cancellationToken)
    {
        if (revealHandle is not { } handle)
        {
            return value;
        }

        await oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var answer = await scope.HostServices.CallHostAsync(
                BlockHostTargets.RevealSecret,
                new BlockSecretRevealRequest(scope.SubjectId, handle, input),
                PoolPluginJson.Default.BlockSecretRevealRequest,
                PoolPluginJson.Default.BlockSecretRevealResponse,
                cancellationToken).ConfigureAwait(false);
            return answer.Values ?? value;
        }
        catch (HostCallFailedException exception) when (exception.Data.TryGetValue(BlockFaults.WorkflowCodeKey, out var code) && !string.IsNullOrWhiteSpace(code))
        {
            throw new PoolBlockCodedException(code, exception.Detail);
        }
        finally
        {
            oneAtATime.Release();
        }
    }
}

internal sealed class PoolBlockCodedException(string code, string message) : Exception(message), IWorkflowCodedException
{
    public string Code => code;
}

internal sealed class DenyAllServiceProvider : IServiceProvider
{
    public static readonly DenyAllServiceProvider Instance = new();

    private DenyAllServiceProvider()
    {
    }

    public object? GetService(Type serviceType) => null;
}

internal sealed class SubCanvasRefusal : ISubCanvasExecutor
{
    public static readonly SubCanvasRefusal Instance = new();

    private SubCanvasRefusal()
    {
    }

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        string subCanvasName, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyDictionary<string, object?>>(Refused());

    public Task<SubCanvasResult> TryExecuteAsync(
        string subCanvasName, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken) =>
        Task.FromException<SubCanvasResult>(Refused());

    private static InvalidOperationException Refused() =>
        new("A plugin block runs no sub-canvas: sub-canvases belong to the host's built-in control-flow blocks.");
}

internal sealed class ExpressionRefusal : IWorkflowBlockExpressions
{
    public static readonly ExpressionRefusal Instance = new();

    private ExpressionRefusal()
    {
    }

    public object? Evaluate(string input, IReadOnlyDictionary<string, object?> variables) =>
        throw new InvalidOperationException("A plugin block evaluates no engine expression: it receives its inputs as values.");
}
