using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal enum CallOwner
{
    Instance,
    Lease,
    Holder,
}

internal sealed class HostCalls(Guid instanceId, IPoolCaller host)
{
    public Task<TResponse> OrderedAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken) =>
        SendAsync(target, request, requestInfo, responseInfo, PoolHostServices.OptionsFor(instanceId), cancellationToken);

    public async Task<TResponse> OrderedAsync<TRequest, TResponse>(
        string target,
        Func<TRequest> build,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken)
    {
        TRequest request;
        try
        {
            request = build();
        }
        catch (PoolCallException exception)
        {
            throw ToPluginException(exception, target);
        }

        return await SendAsync(target, request, requestInfo, responseInfo, PoolHostServices.OptionsFor(instanceId), cancellationToken).ConfigureAwait(false);
    }

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null,
        CallOwner owner = CallOwner.Instance) =>
        SendAsync(
            target,
            request,
            requestInfo,
            responseInfo,
            new PoolCallOptions(deadline ?? PoolHostServices.CallDeadline, null, OwnerOf(instanceId, owner)),
            cancellationToken);

    public static string HolderOwnerOf(Guid instanceId) => instanceId.ToString("N") + "/holder";

    public static string LeaseOwnerOf(Guid instanceId) => instanceId.ToString("N") + "/lease";

    private static string OwnerOf(Guid instanceId, CallOwner owner) =>
        owner switch
        {
            CallOwner.Holder => HolderOwnerOf(instanceId),
            CallOwner.Lease => LeaseOwnerOf(instanceId),
            _ => instanceId.ToString("N"),
        };

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        Func<TRequest> build,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null)
    {
        TRequest request;
        try
        {
            request = build();
        }
        catch (PoolCallException exception)
        {
            throw ToPluginException(exception, target);
        }

        return await SendAsync(
            target,
            request,
            requestInfo,
            responseInfo,
            new PoolCallOptions(deadline ?? PoolHostServices.CallDeadline, null, instanceId.ToString("N")),
            cancellationToken).ConfigureAwait(false);
    }

    private Task<TResponse> UrgentAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline) =>
        SendAsync(
            target,
            request,
            requestInfo,
            responseInfo,
            new PoolCallOptions(deadline ?? PoolHostServices.CallDeadline, null, instanceId.ToString("N"), Urgent: true),
            CancellationToken.None);

    public TResponse Blocking<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline = null) =>
        UrgentAsync(target, request, requestInfo, responseInfo, deadline).GetAwaiter().GetResult();

    public static Exception ToPluginException(PoolCallException exception, string target)
    {
        var data = exception.Data;
        return exception.Code switch
        {
            HostFaultCodes.PermissionDenied when data.TryGetValue(HostFaultData.Permission, out var permission) =>
                new PluginPermissionDeniedException(permission),
            HostFaultCodes.PeerNotAvailable when data.TryGetValue(HostFaultData.PluginTypeId, out var pluginTypeId) =>
                new PeerPluginNotAvailableException(pluginTypeId, data.GetValueOrDefault(HostFaultData.Detail)),
            HostFaultCodes.PeerAmbiguous when data.TryGetValue(HostFaultData.PluginTypeId, out var pluginTypeId)
                && data.TryGetValue(HostFaultData.MatchCount, out var matchCount)
                && int.TryParse(matchCount, NumberStyles.None, CultureInfo.InvariantCulture, out var count) =>
                new PeerPluginAmbiguousException(pluginTypeId, count),
            HostFaultCodes.HostCancelled => new OperationCanceledException(exception.Message),
            HostFaultCodes.PeerFailed => new PeerInvokeException(exception.Message),
            HostFaultCodes.ArgumentInvalid => new ArgumentException(exception.Message),
            HostFaultCodes.InvalidOperation => new InvalidOperationException(exception.Message),
            HostFaultCodes.NotSupported => new NotSupportedException(exception.Message),
            HostFaultCodes.CryptographyFailed => new System.Security.Cryptography.CryptographicException(exception.Message),
            PoolCallCodes.DeadlineExceeded => new TimeoutException(exception.Message),
            PoolCallCodes.RequestTooLarge => new ArgumentException($"The value passed to {target} does not fit into one call of {PoolFrameCodec.MaxFrameBytes} bytes."),
            _ => new HostCallFailedException(target, exception.Code, exception.Message, data),
        };
    }

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            return await host.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw ToPluginException(exception, target);
        }
    }
}
