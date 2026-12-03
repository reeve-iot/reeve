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

internal sealed class HostCalls(Guid instanceId, Guid bindingId, IPoolCaller host)
{
    private int closed;

    public Task<TResponse> OrderedAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        return SendAsync(target, request, requestInfo, responseInfo, OptionsFor(CallOwner.Instance, null, ordered: true, urgent: false), cancellationToken);
    }

    public async Task<TResponse> OrderedAsync<TRequest, TResponse>(
        string target,
        Func<TRequest> build,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        var request = Build(target, build);
        return await SendAsync(target, request, requestInfo, responseInfo, OptionsFor(CallOwner.Instance, null, ordered: true, urgent: false), cancellationToken).ConfigureAwait(false);
    }

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null,
        CallOwner owner = CallOwner.Instance)
    {
        ThrowIfClosed();
        return SendAsync(target, request, requestInfo, responseInfo, OptionsFor(owner, deadline, ordered: false, urgent: false), cancellationToken);
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        Func<TRequest> build,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null)
    {
        ThrowIfClosed();
        var request = Build(target, build);
        return await SendAsync(target, request, requestInfo, responseInfo, OptionsFor(CallOwner.Instance, deadline, ordered: false, urgent: false), cancellationToken).ConfigureAwait(false);
    }

    public TResponse Blocking<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline = null)
    {
        ThrowIfClosed();
        return SendAsync(target, request, requestInfo, responseInfo, OptionsFor(CallOwner.Instance, deadline, ordered: false, urgent: true), CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Close() => Interlocked.Exchange(ref closed, 1);

    public static string HolderOwnerOf(Guid instanceId) => instanceId.ToString("N") + "/holder";

    public static string LeaseOwnerOf(Guid instanceId) => instanceId.ToString("N") + "/lease";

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

    private PoolCallOptions OptionsFor(CallOwner owner, TimeSpan? deadline, bool ordered, bool urgent) =>
        new(
            deadline ?? PoolHostServices.CallDeadline,
            ordered ? instanceId.ToString("N") : null,
            owner switch
            {
                CallOwner.Holder => HolderOwnerOf(instanceId),
                CallOwner.Lease => LeaseOwnerOf(instanceId),
                _ => instanceId.ToString("N"),
            },
            urgent,
            bindingId);

    private static TRequest Build<TRequest>(string target, Func<TRequest> build)
    {
        try
        {
            return build();
        }
        catch (PoolCallException exception)
        {
            throw ToPluginException(exception, target);
        }
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref closed) != 0)
        {
            throw new ObjectDisposedException(nameof(HostCalls), $"The host services of the instance {instanceId:N} are disposed.");
        }
    }

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();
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
