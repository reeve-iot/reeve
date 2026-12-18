using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IFlowScopes
{
    Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken);
}

internal sealed class GrainFlowScopes(
    PluginAssemblyHashes hashes,
    IPoolFileOffers offers,
    IPoolAssignments assignments,
    GrainPoolCallers callers,
    PooledBindings bindings,
    PoolEgressAccess egress,
    IOptions<PluginsOptions> pluginsOptions,
    PoolFailures failures,
    string backendReplicaId,
    ILogger<GrainFlowScopes> logger) : IFlowScopes
{
    private readonly PooledWorkPlaces places = new();

    public async Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken)
    {
        var poolId = assignments.PoolOf(request.PluginTypeId) ?? throw PooledCallFailures.TypeUnplaced(request.PluginTypeId);
        var caller = callers.For(poolId);
        if (!caller.IsConnected)
        {
            throw failures.PoolNotRunningForOpen(poolId);
        }

        var replicaId = PoolHostObservers.IdOf(backendReplicaId, poolId);
        var hash = await hashes.OfAsync(request.AssemblyPath, cancellationToken).ConfigureAwait(false);
        var offer = await offers.ForAsync(replicaId, poolId, request.PluginTypeId, request.AssemblyPath, cancellationToken).ConfigureAwait(false);
        var bound = new PooledBinding(PooledBindingKind.Type, request.PluginTypeId, request.SubjectId, replicaId, request.HostServices, request.Run);
        var opening = Bind(request, bound, poolId, hash, offer);
        try
        {
            await caller.OpenScopeAsync(bound, new ScopeOpen(bound.BindingId, ScopeKind.Flow, backendReplicaId, opening), PoolDeadlines.Call, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            bindings.Unbind(bound);
            throw failures.Map(exception, poolId);
        }
        catch
        {
            bindings.Unbind(bound);
            _ = PooledScope.CloseRemoteAsync(new GrainScopeTransport(caller, bound), logger, bound.BindingId, request.PluginTypeId);
            throw;
        }

        return new PooledScope(bound, poolId, hash, new GrainScopeTransport(caller, bound), failures, bindings, places, logger);
    }

    private byte[] Bind(PooledScopeRequest request, PooledBinding bound, string poolId, string hash, PoolFileOffer offer)
    {
        var settings = egress.Open(bound, poolId);
        try
        {
            var grant = ScopeGrants.From(
                request.PluginTypeId,
                offer.AssemblyPath,
                hash,
                request.HostServices,
                PooledFacades.NamesHeldBy(request.HostServices, PooledBindingKind.Type),
                settings,
                pluginsOptions.Value.CacheMaxEntries,
                offer.FilesDigest);
            bindings.Bind(bound);
            return JsonSerializer.SerializeToUtf8Bytes(new OpenScopeRequest(bound.BindingId, request.SubjectId, grant), PoolPluginJson.Default.OpenScopeRequest);
        }
        catch
        {
            try
            {
                egress.Close(bound);
            }
            finally
            {
                bindings.Unbind(bound);
            }

            throw;
        }
    }
}
