using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class HostEndpoints(
    PooledBindings bindings, IPooledInstanceHosts hosts, Func<PoolReplicaId, string?> poolOf, ILogger<HostEndpoints> logger)
{
    public void Handle<TRequest, TResponse>(
        IPoolHandlers handlers,
        PoolReplicaId replicaId,
        string target,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<TRequest, Guid> subjectOf,
        Func<PooledBinding, TRequest, CancellationToken, Task<TResponse>> handler,
        BindingKinds accepts = BindingKinds.Any,
        Func<Exception, PoolCallException?>? faultOf = null) =>
        handlers.Handle(target, requestInfo, responseInfo, async (request, context, cancellationToken) =>
        {
            var subjectId = subjectOf(request);
            try
            {
                var binding = await ResolveAsync(target, context, replicaId, subjectId, accepts, cancellationToken).ConfigureAwait(false);
                return await handler(binding, request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not PoolCallException && !cancellationToken.IsCancellationRequested)
            {
                var fault = faultOf?.Invoke(exception) ?? HostFaultMapping.ToCallException(exception);
                LogHostFailure(fault, exception, target, subjectId);
                throw fault;
            }
        });

    private async ValueTask<PooledBinding> ResolveAsync(
        string target, PoolRequestContext context, PoolReplicaId replicaId, Guid subjectId, BindingKinds accepts, CancellationToken cancellationToken)
    {
        if (context.Meta.TryGetValue(PoolRequestMeta.Binding, out var named))
        {
            return ResolveNamed(target, named, replicaId, subjectId, accepts);
        }

        if ((accepts & BindingKinds.Instance) == 0 || poolOf(replicaId) is not { } askingPoolId)
        {
            LogBindingUnknown(logger, target, subjectId);
            throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The call names no binding and its target serves no plugin instance of the pool that asked.");
        }

        return (await hosts.GetAsync(subjectId, askingPoolId, cancellationToken).ConfigureAwait(false)).Binding;
    }

    private PooledBinding ResolveNamed(string target, string named, PoolReplicaId replicaId, Guid subjectId, BindingKinds accepts)
    {
        var binding = Guid.TryParseExact(named, "N", out var bindingId) ? bindings.Find(bindingId, replicaId) : null;
        if (binding is null || binding.SubjectId != subjectId)
        {
            LogBindingUnknown(logger, target, subjectId);
            throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The call names no binding of this pool replica that serves its subject.");
        }

        if ((accepts & KindOf(binding)) == 0)
        {
            LogKindRefused(logger, target, binding.Kind, binding.SubjectId);
            throw new PoolCallException(HostFaultCodes.FacadeNotGranted, $"The host call {target} does not serve a {binding.Kind} binding.");
        }

        return binding;
    }

    private void LogHostFailure(PoolCallException fault, Exception exception, string target, Guid subjectId)
    {
        if (fault.Code != HostFaultCodes.HostFailed)
        {
            return;
        }

        if (exception is DeviceCommandTimeoutException)
        {
            LogFacadeTimedOut(logger, exception, target, subjectId);
        }
        else
        {
            LogFacadeFailed(logger, exception, target, subjectId);
        }
    }

    private static BindingKinds KindOf(PooledBinding binding) => binding.Kind switch
    {
        PooledBindingKind.Instance => BindingKinds.Instance,
        PooledBindingKind.Type => BindingKinds.Type,
        PooledBindingKind.Viewer => BindingKinds.Viewer,
        _ => throw new InvalidOperationException($"The binding kind {binding.Kind} is not a known case."),
    };

    public static T Facade<T>(PooledBinding binding)
        where T : class =>
        binding.HostServices.TryGet<T>()
        ?? throw new PoolCallException(HostFaultCodes.FacadeNotGranted, $"The binding's host services hold no {typeof(T).Name}.");

    [LoggerMessage(Level = LogLevel.Debug, Message = "The host call {Target} was refused for the subject {SubjectId:N}, which its binding does not serve in this pool replica.")]
    private static partial void LogBindingUnknown(ILogger logger, string target, Guid subjectId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The host call {Target} was refused for the {Kind} binding of the subject {SubjectId:N}.")]
    private static partial void LogKindRefused(ILogger logger, string target, PooledBindingKind kind, Guid subjectId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The host facade behind {Target} failed for the binding subject {SubjectId:N}.")]
    private static partial void LogFacadeFailed(ILogger logger, Exception exception, string target, Guid subjectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The host facade behind {Target} timed out waiting for a device adapter for the binding subject {SubjectId:N}.")]
    private static partial void LogFacadeTimedOut(ILogger logger, Exception exception, string target, Guid subjectId);
}
