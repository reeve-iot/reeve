using System.Collections.Concurrent;
using System.Text.Json;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativeScopeHost(NativePluginHost plugins, IScopeHost pool) : IScopeHost
{
    private static readonly PoolPluginJson Json = PoolPluginJson.Default;

    private readonly ConcurrentDictionary<Guid, NativeUse> scopes = new();

    public NativeUse? Find(PoolRequestContext context) =>
        context.Meta.TryGetValue(PoolRequestMeta.Binding, out var binding) && Guid.TryParseExact(binding, "N", out var bindingId)
        && scopes.TryGetValue(bindingId, out var use) && !use.Plugin.IsGone
            ? use
            : null;

    public async Task<ReadOnlyMemory<byte>> OpenAsync(ReadOnlyMemory<byte> opening, bool describe, CancellationToken cancellationToken)
    {
        if (JsonSerializer.Deserialize(opening.Span, Json.OpenScopeRequest) is not { Grant.PluginTypeId.Length: > 0 } request
            || await plugins.UseAsync(request.Grant.PluginTypeId, request.Grant.FilesDigest, null, cancellationToken).ConfigureAwait(false) is not { } use)
        {
            return await pool.OpenAsync(opening, describe, cancellationToken).ConfigureAwait(false);
        }

        if (!scopes.TryAdd(request.BindingId, use))
        {
            use.Dispose();
            throw new PoolCallException(PluginCallCodes.InstanceExists, $"The binding {request.BindingId:N} is already open in this pool.");
        }

        try
        {
            use.ActFor(request.SubjectId, request.BindingId);
            await use.ManageAsync(ScopeTargets.Open, request, Json.OpenScopeRequest, PoolProtocolJson.Default.PoolEmpty, cancellationToken, PoolDeadlines.Call).ConfigureAwait(false);
            return describe ? JsonSerializer.SerializeToUtf8Bytes(use.Describe(), Json.PluginTypeDescriptor) : ReadOnlyMemory<byte>.Empty;
        }
        catch
        {
            await CloseAsync(request.BindingId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public CancellationToken EndedOf(Guid bindingId) =>
        scopes.TryGetValue(bindingId, out var use) ? use.Plugin.Crash : pool.EndedOf(bindingId);

    public async Task CloseAsync(Guid bindingId, CancellationToken cancellationToken)
    {
        if (!scopes.TryRemove(bindingId, out var use))
        {
            await pool.CloseAsync(bindingId, cancellationToken).ConfigureAwait(false);
            return;
        }

        using (use)
        {
            await use.EndAsync(ScopeTargets.Close, new ScopeRef(bindingId), Json.ScopeRef, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task ReleaseAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        plugins.ReleaseType(pluginTypeId);
        return pool.ReleaseAsync(pluginTypeId, cancellationToken);
    }
}
