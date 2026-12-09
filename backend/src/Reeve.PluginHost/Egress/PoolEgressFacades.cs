using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Egress;

internal static class PoolEgressFacades
{
    public static void Register(PoolFacades facades, HostCallIdentity identity, ScopeGrant grant, HostCalls calls, TimeProvider timeProvider, ILogger logger, bool connectsFromOutside)
    {
        var shared = new SharedPieces(identity.SubjectId, calls, timeProvider, logger);
        facades.Own(shared);
        facades.Add<IHostTlsTrust>(HostFacades.TlsTrust, shared.Trust);
        if (grant.Egress is { } egress)
        {
            facades.Add<IHttpEgress>(
                HostFacades.HttpEgress,
                () => new PoolHttpEgress(identity.SubjectId, egress, calls, logger, shared.Trust(), shared.Reports(), timeProvider, connectsFromOutside: connectsFromOutside, transport: PoolHttpEgress.SocketsTransport));
        }
    }

    private sealed class SharedPieces(Guid instanceId, HostCalls calls, TimeProvider timeProvider, ILogger logger) : IAsyncDisposable
    {
        private readonly object gate = new();
        private PoolTlsTrust? trust;
        private PoolTlsReports? reports;

        public PoolTlsTrust Trust()
        {
            lock (gate)
            {
                return trust ??= new PoolTlsTrust(instanceId, calls, logger);
            }
        }

        public PoolTlsReports Reports()
        {
            lock (gate)
            {
                return reports ??= new PoolTlsReports(instanceId, calls, timeProvider, logger);
            }
        }

        public async ValueTask DisposeAsync()
        {
            PoolTlsReports? closingReports;
            PoolTlsTrust? closingTrust;
            lock (gate)
            {
                closingReports = reports;
                closingTrust = trust;
            }

            try
            {
                if (closingReports is not null)
                {
                    await closingReports.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                closingTrust?.Dispose();
            }
        }
    }
}
