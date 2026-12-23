using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativeUse(NativePluginHost host, NativePlugin plugin, NativeSession session) : IDisposable
{
    private Guid? subject;

    public NativePlugin Plugin => plugin;

    public NativeSession Session => session;

    public PluginTypeDescriptor Describe() => new(session.File.PluginTypeId, session.File.Declared.Factory, session.File.Declared.Parts);

    public void ActFor(Guid subjectId)
    {
        subject = subjectId;
        session.Guard.Admit(subjectId);
    }

    public void Dispose()
    {
        if (subject is { } admitted)
        {
            session.Guard.Dismiss(admitted);
        }

        host.Release(plugin);
    }

    public async Task<TResponse> ManageAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, CancellationToken cancellationToken, TimeSpan? deadline = null)
    {
        try
        {
            return await session.Link.CallAsync(target, request, requestInfo, responseInfo, new PoolCallOptions(Deadline: deadline), cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.SessionEnded && plugin.IsGone)
        {
            throw new PoolCallException(PluginCallCodes.PluginFailed, (await plugin.Ended.WaitAsync(cancellationToken).ConfigureAwait(false)).Text, innerException: exception);
        }
    }

    public async Task EndAsync<TRequest>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, CancellationToken cancellationToken)
    {
        try
        {
            await session.Link.CallAsync(target, request, requestInfo, PoolProtocolJson.Default.PoolEmpty, new PoolCallOptions(Deadline: PoolDeadlines.Call), cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.SessionEnded && plugin.IsGone)
        {
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.DeadlineExceeded)
        {
            plugin.EndUnanswered(target);
        }
        catch (OperationCanceledException)
        {
            plugin.EndUnanswered(target);
            throw;
        }
    }

    public async Task<JsonElement> ForwardAsync(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken) =>
        await session.Link.SendAsync(context.Target, PoolPayload.Bytes(payload), default, context.Meta, cancellationToken).ConfigureAwait(false) switch
        {
            EnvelopeOutcome.Ok ok => PoolPayload.Element(ok.Payload),
            EnvelopeOutcome.Failed failed => throw failed.ToException(),
            var outcome => throw new InvalidOperationException($"The envelope outcome {outcome.GetType().Name} is not a known case."),
        };
}
