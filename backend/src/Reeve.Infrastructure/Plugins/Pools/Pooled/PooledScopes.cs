using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledScopeRequest(
    string PluginTypeId, string AssemblyPath, Guid SubjectId, IPluginHostServices HostServices,
    PluginDeclaration Declared, string? Version)
{
    public PooledRunContext? Run { get; init; }
}

internal interface IPooledScopes
{
    Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken);

    Task ReleaseTypeAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed partial class PooledScopes(
    IPooledTypeVerification verification,
    PluginAssemblyHashes hashes,
    IPoolFileOffers offers,
    IPoolReplicas replicas,
    IPoolPublications publications,
    IPoolAssignments assignments,
    PoolCalls calls,
    PooledBindings bindings,
    PoolEgressAccess egress,
    IOptions<PluginsOptions> pluginsOptions,
    IPoolHostRefusals refusals,
    ILogger<PooledScopes> logger) : IPooledScopes, IMisplacedScopes, IFlowScopes, IOpenScopePaths
{
    [SingleNodeState("The scopes this process holds open in the pool replicas it opened them on, with the assembly each one runs. A peer replica holds its own, and a restarted process starts with none because its pools ended with it.")]
    private readonly ConcurrentDictionary<Guid, (PooledBinding Binding, string AssemblyPath)> held = new();

    [SingleNodeState("The scopes this process holds open, by binding, once the pool answered the open. A peer replica holds its own, and a restarted process starts with none because its pools ended with it.")]
    private readonly ConcurrentDictionary<Guid, PooledScope> live = new();

    private readonly PooledWorkPlaces places = new();

    public IReadOnlyCollection<string> OpenAssemblyPaths() =>
        [.. held.Values.Where(entry => !entry.Binding.Ended.IsCancellationRequested).Select(entry => entry.AssemblyPath)];

    public async Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken)
    {
        while (true)
        {
            var scope = await OpenOnceAsync(request, cancellationToken).ConfigureAwait(false);
            if (!IsMisplaced(scope))
            {
                return scope;
            }

            await scope.DisposeAsync().ConfigureAwait(false);
            await ReleaseInPoolAsync(scope.PoolId, request.PluginTypeId, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<int> EndMisplacedAsync(CancellationToken cancellationToken)
    {
        var misplaced = live.Values.Where(IsMisplaced).ToArray();
        if (misplaced.Length == 0)
        {
            return 0;
        }

        await Task.WhenAll(misplaced.Select(scope => EndAsync(scope, cancellationToken))).ConfigureAwait(false);
        await Task.WhenAll(misplaced
            .Select(scope => (scope.PluginTypeId, scope.PoolId))
            .Distinct()
            .Select(entry => ReleaseInPoolAsync(entry.PoolId, entry.PluginTypeId, cancellationToken))).ConfigureAwait(false);
        return misplaced.Length;
    }

    private static async Task EndAsync(PooledScope scope, CancellationToken cancellationToken)
    {
        await scope.DisposeAsync().ConfigureAwait(false);
        await scope.Closed.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool IsMisplaced(PooledScope scope) =>
        assignments.PoolOf(scope.PluginTypeId) is { } placed && !string.Equals(placed, scope.PoolId, StringComparison.Ordinal);

    private Task ReleaseInPoolAsync(string poolId, string pluginTypeId, CancellationToken cancellationToken) =>
        replicas.TryGetLocal(poolId) is { } replica ? ReleaseInAsync(replica, pluginTypeId, cancellationToken) : Task.CompletedTask;

    private async Task<PooledScope> OpenOnceAsync(PooledScopeRequest request, CancellationToken cancellationToken)
    {
        var replica = await ReplicaFor(request.PluginTypeId, cancellationToken).ConfigureAwait(false);
        var hash = await hashes.OfAsync(request.AssemblyPath, cancellationToken).ConfigureAwait(false);
        await verification.EnsureAsync(
            replica, new PooledTypeSource(request.PluginTypeId, request.Version, request.AssemblyPath, hash, request.Declared), cancellationToken).ConfigureAwait(false);
        var offer = await offers.ForAsync(replica, request.PluginTypeId, request.AssemblyPath, cancellationToken).ConfigureAwait(false);
        var bound = new PooledBinding(PooledBindingKind.Type, request.PluginTypeId, request.SubjectId, replica.ReplicaId, request.HostServices, request.Run);
        var settings = egress.Open(bound, replica.PoolId);
        ScopeGrant grant;
        try
        {
            grant = ScopeGrants.From(
                request.PluginTypeId,
                offer.AssemblyPath,
                hash,
                request.HostServices,
                PooledFacades.NamesHeldBy(request.HostServices, PooledBindingKind.Type),
                settings,
                pluginsOptions.Value.CacheMaxEntries,
                offer.FilesDigest);
            bindings.Bind(bound);
            held[bound.BindingId] = (bound, request.AssemblyPath);
            _ = bound.Ended.Register(() => held.TryRemove(bound.BindingId, out _));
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

        try
        {
            await calls.CallAsync(
                replica.ReplicaId,
                ScopeTargets.Open,
                new OpenScopeRequest(bound.BindingId, request.SubjectId, grant),
                PoolPluginJson.Default.OpenScopeRequest,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(PoolDeadlines.Call, Class: PoolCallClass.Normal),
                cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code is not PoolCallCodes.DeadlineExceeded)
        {
            bindings.Unbind(bound);
            throw calls.Failures.Map(exception, replica.PoolId);
        }
        catch (Exception exception)
        {
            bindings.Unbind(bound);
            _ = PooledScope.CloseRemoteAsync(new SessionScopeTransport(calls, bound.ReplicaId, bound.BindingId), logger, bound.BindingId, request.PluginTypeId);
            if (exception is PoolCallException unanswered)
            {
                throw calls.Failures.Map(unanswered, replica.PoolId);
            }

            throw;
        }

        var opened = new PooledScope(bound, replica.PoolId, hash, new SessionScopeTransport(calls, bound.ReplicaId, bound.BindingId), calls.Failures, bindings, places, logger);
        live[bound.BindingId] = opened;
        _ = bound.Ended.Register(() => live.TryRemove(bound.BindingId, out _));
        return opened;
    }

    public Task ReleaseTypeAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        Task.WhenAll(publications.Published.Select(replica => ReleaseInAsync(replica, pluginTypeId, cancellationToken)));

    private async Task ReleaseInAsync(PoolReplica replica, string pluginTypeId, CancellationToken cancellationToken)
    {
        if (!calls.IsPublished(replica.ReplicaId))
        {
            return;
        }

        try
        {
            await calls.CallAsync(
                replica.ReplicaId,
                ScopeTargets.Release,
                new TypeReleaseRequest(pluginTypeId),
                PoolPluginJson.Default.TypeReleaseRequest,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(PoolDeadlines.Call, Class: PoolCallClass.Normal),
                cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            LogReleaseFailed(logger, replica.PoolId, pluginTypeId, exception.Code, PoolCallLimits.CutMessage(exception.Message));
        }
    }

    private async Task<PoolReplica> ReplicaFor(string pluginTypeId, CancellationToken cancellationToken)
    {
        var poolId = assignments.PoolOf(pluginTypeId) ?? throw PooledCallFailures.TypeUnplaced(pluginTypeId);
        return replicas.TryGetLocal(poolId)
            ?? throw await NotRunningAsync(pluginTypeId, poolId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PooledPluginCallException> NotRunningAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken) =>
        await refusals.ForPooledTypeAsync(pluginTypeId, poolId, cancellationToken).ConfigureAwait(false) is { } refusal
            ? PooledCallFailures.NotPoolHost(refusal)
            : calls.Failures.PoolNotRunningForOpen(poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool '{PoolId}' did not release the plugin type {PluginTypeId}: {Code}: {Message}")]
    private static partial void LogReleaseFailed(ILogger logger, string poolId, string pluginTypeId, string code, string? message);
}
