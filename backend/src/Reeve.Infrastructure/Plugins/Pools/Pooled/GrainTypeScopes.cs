using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginHost.Grains;
using Reeve.Workloads.Abstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface ITypeScopes
{
    Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken);
}

internal sealed class GrainTypeScopes(
    IPluginBuilds builds,
    IPoolAssignments assignments,
    Func<GrainPoolCallers> callers,
    PooledBindings bindings,
    PoolEgressAccess egress,
    IOptions<PluginsOptions> pluginsOptions,
    IPooledTypeJudge judge,
    PoolFailures failures,
    string backendReplicaId,
    string backendIncarnation,
    ILogger<GrainTypeScopes> logger) : ITypeScopes, IOpenScopePaths
{
    private readonly PooledWorkPlaces places = new();

    [SingleNodeState("The type scopes this process holds open, with the assembly each one runs. A peer replica holds its own, and a restarted process starts with none because its flows and runs ended with it.")]
    private readonly ConcurrentDictionary<Guid, PluginBuildRef> held = new();

    [SingleNodeState("The builds this process has had a pool describe and judged to match their declaration. A peer replica judges for itself, and a restarted process asks the pool again on the first scope of each build.")]
    private readonly ConcurrentDictionary<string, bool> judged = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> OpenAssemblyPaths() => [.. held.Values.OfType<PluginBuildRef.InDirectory>().Select(build => build.EntryPath)];

    public async Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken)
    {
        var poolId = assignments.PoolOf(request.PluginTypeId) ?? throw PooledCallFailures.TypeUnplaced(request.PluginTypeId);
        var caller = callers().For(poolId);
        if (!caller.IsConnected)
        {
            throw failures.PoolNotRunningForOpen(poolId);
        }

        var replicaId = PoolHostObservers.IdOf(backendReplicaId, poolId);
        var hash = await builds.AssemblySha256Async(request.Build, cancellationToken).ConfigureAwait(false);
        var list = (await builds.OpenAsync(request.Build, cancellationToken).ConfigureAwait(false)).Files;
        var source = new PooledTypeSource(request.PluginTypeId, request.Version, request.Build, hash, request.Declared);
        var judgedKey = $"{poolId}\n{request.PluginTypeId.ToLowerInvariant()}\n{hash}\n{list.Digest}";
        var describe = !judged.ContainsKey(judgedKey);
        var bound = new PooledBinding(PooledBindingKind.Type, request.PluginTypeId, request.SubjectId, replicaId, request.HostServices, request.Run);
        var opening = Bind(request, bound, poolId, hash, list);
        var transport = new GrainScopeTransport(caller, bound);
        ReadOnlyMemory<byte> answer;
        try
        {
            answer = await caller.OpenScopeAsync(
                bound, new ScopeOpen(bound.BindingId, request.Run is null ? request.Kind : ScopeKind.Run, backendReplicaId, opening, request.SubjectId, describe, backendIncarnation), PoolDeadlines.Call, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (describe && PooledTypeVerification.RefusesTheBuild(exception.Code) && !judge.IsBetweenBuilds(poolId))
        {
            bindings.Unbind(bound);
            var refusal = judge.Refuse(poolId, source, new DescribeRefusal(exception.Code, exception.Message));
            throw PooledCallFailures.Verification(refusal.Code, refusal.Problem);
        }
        catch (PoolCallException exception) when (describe && PooledTypeVerification.RefusesTheBuild(exception.Code))
        {
            bindings.Unbind(bound);
            throw failures.DescribeBetweenBuilds(request.PluginTypeId, poolId, exception.Code, exception.Message);
        }
        catch (PoolCallException exception) when (exception.Code is PoolCallCodes.DeadlineExceeded or PoolCallCodes.SessionEnded)
        {
            bindings.Unbind(bound);
            _ = PooledScope.CloseRemoteAsync(transport, logger, bound.BindingId, request.PluginTypeId);
            throw failures.Map(exception, poolId);
        }
        catch (PoolCallException exception)
        {
            bindings.Unbind(bound);
            throw failures.Map(exception, poolId);
        }
        catch
        {
            bindings.Unbind(bound);
            _ = PooledScope.CloseRemoteAsync(transport, logger, bound.BindingId, request.PluginTypeId);
            throw;
        }

        if (describe)
        {
            await JudgeAsync(source, poolId, judgedKey, answer, bound, transport, request.PluginTypeId).ConfigureAwait(false);
        }

        held[bound.BindingId] = request.Build;
        _ = bound.Ended.Register(() => held.TryRemove(bound.BindingId, out _));
        return new PooledScope(bound, poolId, hash, transport, failures, bindings, places, logger);
    }

    private async Task JudgeAsync(
        PooledTypeSource source, string poolId, string judgedKey, ReadOnlyMemory<byte> answer, PooledBinding bound, GrainScopeTransport transport, string pluginTypeId)
    {
        PooledTypeRefusal? refusal;
        try
        {
            var described = JsonSerializer.Deserialize(answer.Span, PoolPluginJson.Default.PluginTypeDescriptor)
                ?? throw new PoolCallException(PoolCallCodes.MalformedResponse, "The pool described the plugin type with an empty answer.");
            if (judge.IsBetweenBuilds(poolId) && PluginDeclarations.FirstDifference(source.Declared, PluginDeclarations.Of(described)) is { } difference)
            {
                throw failures.DescribeBetweenBuilds(
                    pluginTypeId, poolId, PluginCallCodes.DeclarationMismatch,
                    $"its declaration differs at {difference}.");
            }

            refusal = judge.Judge(poolId, source, described);
        }
        catch
        {
            await EndAsync(bound, transport, pluginTypeId).ConfigureAwait(false);
            throw;
        }

        if (refusal is null)
        {
            judged[judgedKey] = true;
            return;
        }

        await EndAsync(bound, transport, pluginTypeId).ConfigureAwait(false);
        throw PooledCallFailures.Verification(refusal.Code, refusal.Problem);
    }

    private async Task EndAsync(PooledBinding bound, GrainScopeTransport transport, string pluginTypeId)
    {
        bindings.Unbind(bound);
        await PooledScope.CloseRemoteAsync(transport, logger, bound.BindingId, pluginTypeId).ConfigureAwait(false);
    }

    private byte[] Bind(PooledScopeRequest request, PooledBinding bound, string poolId, string hash, PluginFileList list)
    {
        var settings = egress.Open(bound, poolId);
        try
        {
            var grant = ScopeGrants.From(
                request.PluginTypeId,
                list.EntryPath,
                hash,
                request.HostServices,
                PooledFacades.NamesHeldBy(request.HostServices, PooledBindingKind.Type),
                settings,
                pluginsOptions.Value.CacheMaxEntries,
                list.Digest);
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
