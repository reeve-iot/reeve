using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.OAuth;

public interface IPluginOAuthEgress
{
    bool AdmitsTokenEndpoint(IReadOnlyCollection<string> grantedHosts, Uri tokenEndpoint);

    HttpClient CreateTokenClient(string pluginTypeId, Guid pendingInstanceId, IReadOnlyCollection<string> grantedHosts);
}

public sealed class PluginOAuthEgress(
    SsrfGuard guard,
    IOptions<SsrfGuardOptions> ssrfOptions,
    IOptions<PluginEgressOptions> egressOptions,
    OpenEgressAlerts openAlerts,
    IBlockedEgressRecorder blockedEgress,
    ILoggerFactory loggerFactory) : IPluginOAuthEgress
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    public bool AdmitsTokenEndpoint(IReadOnlyCollection<string> grantedHosts, Uri tokenEndpoint) =>
        PluginEgressAllowlistHandler.Admits(ScopeOf(grantedHosts), tokenEndpoint);

    public HttpClient CreateTokenClient(string pluginTypeId, Guid pendingInstanceId, IReadOnlyCollection<string> grantedHosts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        ArgumentNullException.ThrowIfNull(grantedHosts);
        var scope = ScopeOf(grantedHosts);
        var ssrf = ssrfOptions.Value;
        var logger = loggerFactory.CreateLogger($"Plugin.{pluginTypeId}.{pendingInstanceId:N}");
        var guarded = guard.CreateGuardedHandler(
            ssrf.ConnectTimeout, ssrf.RequestTimeout,
            allowAutoRedirect: false,
            pluginEgress: new PluginConnectPolicy(scope, egressOptions.Value.LanOnlyThroughOwnerAddresses),
            tlsSubsystem: $"plugin:{pluginTypeId}:{pendingInstanceId:N}");
        var sink = new PluginHttpCallSink(logger, openAlerts, pluginTypeId, instanceId: null, blockedEgress);
        return new HttpClient(PooledHttpEgress.Chain(scope, pluginTypeId, logger, sink, guarded), disposeHandler: true)
        {
            Timeout = RequestTimeout,
        };
    }

    private static PluginEgressScope ScopeOf(IReadOnlyCollection<string> grantedHosts) =>
        PluginEgressScope.FromGrant(PluginHostScope.FromTokens(grantedHosts));
}
