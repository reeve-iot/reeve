using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests;

internal static class TestIdentity
{
    public static HostCallIdentity Of(Guid instanceId, Guid? bindingId = null) =>
        new(instanceId, bindingId ?? Guid.NewGuid(), PoolOwners.Instance(instanceId), true);

    public static HostCallIdentity Of(CreateInstanceRequest request) => Of(request.InstanceId, request.BindingId);

    public static HostCallIdentity OfType(string pluginTypeId, Guid? bindingId = null) =>
        new(Guid.NewGuid(), bindingId ?? Guid.NewGuid(), PoolOwners.Type(pluginTypeId), false);

    public static PoolHostServices Services(CreateInstanceRequest request, IPoolCaller host, TimeProvider timeProvider, ILoggerFactory loggerFactory) =>
        new(Of(request), request.Grant, host, timeProvider, loggerFactory, connectsFromOutside: false);

    public static PoolFacades Facades(CreateInstanceRequest request, HostCalls calls, TimeProvider timeProvider, ILogger logger, ILogger? pluginLogger = null) =>
        new(Of(request), request.Grant, calls, timeProvider, logger, connectsFromOutside: false, pluginLogger: pluginLogger);

    public static IAsyncDisposable Disposing(this PoolFacades facades) => new FacadesDisposal(facades);

    public static CreateInstanceRequest With(this CreateInstanceRequest request, Func<ScopeGrant, ScopeGrant> change) =>
        request with { Grant = change(request.Grant) };

    public static ScopeGrant GrantOf(IReadOnlyList<string> facades, PoolEgressSettings? egress = null, string pluginTypeId = "type", string assemblyPath = "path") =>
        new(pluginTypeId, assemblyPath, "sha", "replica", [], true, [], 0, facades, egress, 10_000, null);

    private sealed class FacadesDisposal(PoolFacades facades) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => facades.DisposeAsync(new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System));
    }
}
