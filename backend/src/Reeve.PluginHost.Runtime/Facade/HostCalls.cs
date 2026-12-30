using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class HostCalls(HostCallIdentity identity, IPoolCaller host)
{
    public static readonly IReadOnlySet<string> InternalFailureCodes = new HashSet<string>
    {
        PoolCallCodes.Busy,
        HostFaultCodes.FacadeNotGranted,
        HostFaultCodes.HostFailed,
        PoolCallCodes.SessionEnded,
        PluginCallCodes.InstanceUnknown,
        PoolCallCodes.HandlerFailed,
        PoolCallCodes.TargetUnknown,
        PoolCallCodes.MalformedRequest,
        PoolCallCodes.MalformedResponse,
        PoolCallCodes.ResponseTooLarge,
    };

    private int closed;

    public Task<TResponse> OrderedAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        bool mayRepeat = false)
    {
        ThrowIfClosed();
        return SendAsync(target, request, requestInfo, responseInfo, OptionsFor(null, ordered: true, PoolCallClass.Normal, mayRepeat), cancellationToken);
    }

    public async Task<TResponse> OrderedAsync<TRequest, TResponse>(
        string target,
        Func<TRequest> build,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        bool mayRepeat = false)
    {
        ThrowIfClosed();
        var request = Build(target, build);
        return await SendAsync(target, request, requestInfo, responseInfo, OptionsFor(null, ordered: true, PoolCallClass.Normal, mayRepeat), cancellationToken).ConfigureAwait(false);
    }

    public Task<TResponse> OrderedAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolRoute.Binding route,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        return SendAsync(target, request, requestInfo, responseInfo, OptionsFor(null, ordered: true, PoolCallClass.Normal) with { Route = route, Lane = PoolOwners.Lane(route.BindingId) }, cancellationToken);
    }

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null,
        PoolCallClass callClass = PoolCallClass.Normal,
        PoolRoute? route = null)
    {
        ThrowIfClosed();
        var options = OptionsFor(deadline, ordered: false, callClass);
        return SendAsync(target, request, requestInfo, responseInfo, route is null ? options : options with { Route = route }, cancellationToken);
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        Func<TRequest> build,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null,
        string? work = null)
    {
        ThrowIfClosed();
        var request = Build(target, build);
        var options = OptionsFor(deadline, ordered: false, PoolCallClass.Normal);
        return await SendAsync(target, request, requestInfo, responseInfo, work is null ? options : AsWork(options, work), cancellationToken).ConfigureAwait(false);
    }

    public Task<TResponse> UnboundedAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        string work,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        var options = AsWork(new PoolCallOptions(Route: RouteOf(mayRepeat: false)), work);
        return SendAsync(target, request, requestInfo, responseInfo, options, cancellationToken);
    }

    public TResponse Blocking<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline = null)
    {
        ThrowIfClosed();
        return SendAsync(target, request, requestInfo, responseInfo, OptionsFor(deadline, ordered: false, PoolCallClass.Urgent), CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Close() => Interlocked.Exchange(ref closed, 1);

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
            HostFaultCodes.ArgumentInvalid or PluginCallCodes.ValueNotCarried => new ArgumentException(exception.Message),
            HostFaultCodes.InvalidOperation or ScriptHostCodes.NoRunContext => new InvalidOperationException(exception.Message),
            HostFaultCodes.NotSupported => new NotSupportedException(exception.Message),
            HostFaultCodes.CryptographyFailed => new System.Security.Cryptography.CryptographicException(exception.Message),
            HostFaultCodes.LimitReached => new HostLimitReachedException(exception.Message, data.GetValueOrDefault(HostFaultData.Resource), data.GetValueOrDefault(HostFaultData.Limit)),
            PoolCallCodes.DeadlineExceeded => new TimeoutException(exception.Message),
            PoolCallCodes.RequestTooLarge => new ArgumentException($"The value passed to {target} does not fit into one call of {PoolPayloadLimits.MaxEnvelopeBytes} bytes."),
            _ => new HostCallFailedException(target, exception.Code, exception.Message, data),
        };
    }

    private PoolCallOptions OptionsFor(TimeSpan? deadline, bool ordered, PoolCallClass callClass, bool mayRepeat = false) =>
        new(
            deadline ?? PoolDeadlines.Call,
            ordered ? PoolOwners.Lane(identity.ForInstance ? identity.SubjectId : identity.BindingId) : null,
            identity.Owner,
            callClass,
            RouteOf(mayRepeat));

    private PoolCallOptions AsWork(PoolCallOptions options, string work) =>
        options with { Owner = PoolOwners.Work(identity.Owner, work), Work = work };

    private PoolRoute RouteOf(bool mayRepeat) =>
        identity.ForInstance ? new PoolRoute.Instance(identity.SubjectId, mayRepeat) : new PoolRoute.Binding(identity.BindingId);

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
            throw new ObjectDisposedException(
                nameof(HostCalls),
                identity.ForInstance
                    ? $"The host services of {identity.Owner} are disposed."
                    : $"The host services of {identity.Owner} ended with the scope they were opened for.");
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
