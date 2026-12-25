using System.Collections.Concurrent;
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
    private static readonly PoolPluginJson Json = PoolPluginJson.Default;

    private readonly ConcurrentDictionary<Guid, Guid> viewers = new();
    private Guid? subject;
    private Guid? scope;
    private volatile bool ranFlowStep;

    public NativePlugin Plugin => plugin;

    public NativeSession Session => session;

    public PluginTypeDescriptor Describe() => new(session.File.PluginTypeId, session.File.Declared.Factory, session.File.Declared.Parts);

    public void ActFor(Guid subjectId, Guid? bindingId = null)
    {
        subject = subjectId;
        session.Guard.Admit(subjectId);
        if (bindingId is { } own)
        {
            scope = own;
            session.Guard.AdmitBinding(own);
        }
    }

    public void Dispose()
    {
        if (subject is { } admitted)
        {
            session.Guard.Dismiss(admitted);
        }

        if (scope is { } own)
        {
            session.Guard.DismissBinding(own);
        }

        foreach (var sessionId in viewers.Keys)
        {
            EndViewer(sessionId);
        }

        host.Release(plugin, ranFlowStep);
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

    public Task<JsonElement> ForwardAsync(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken) => context.Target switch
    {
        FlowTargets.InstanceActionSubmit or FlowTargets.InstanceRepairSubmit => StepAsync(context, payload, cancellationToken),
        CameraTargets.Open => OpenViewerAsync(context, payload, cancellationToken),
        CameraTargets.Close => CloseViewerAsync(context, payload, cancellationToken),
        FlowTargets.ConfigStart or FlowTargets.ConfigSubmit or FlowTargets.RepairStart or FlowTargets.RepairSubmit => FlowStepAsync(context, payload, cancellationToken),
        _ => SendAsync(context, payload, cancellationToken),
    };

    private Task<JsonElement> FlowStepAsync(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken)
    {
        ranFlowStep = true;
        return SendAsync(context, payload, cancellationToken);
    }

    private async Task<JsonElement> StepAsync(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken)
    {
        if (NativeGuard.BindingOfStep(context.Target, payload) is not { } bindingId)
        {
            return await SendAsync(context, payload, cancellationToken).ConfigureAwait(false);
        }

        session.Guard.AdmitBinding(bindingId);
        try
        {
            return await SendAsync(context, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            session.Guard.DismissBinding(bindingId);
        }
    }

    private async Task<JsonElement> OpenViewerAsync(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken)
    {
        var viewer = payload.Deserialize(Json.WebRtcOpenRequest)!;
        if (!viewers.TryAdd(viewer.SessionId, viewer.ViewerBinding))
        {
            return await SendAsync(context, payload, cancellationToken).ConfigureAwait(false);
        }

        session.Guard.AdmitBinding(viewer.ViewerBinding);
        var opened = false;
        try
        {
            var answer = await SendAsync(context, payload, cancellationToken).ConfigureAwait(false);
            opened = answer.Deserialize(Json.WebRtcOpenAnswer) is { Opened: true };
            return answer;
        }
        finally
        {
            if (!opened)
            {
                EndViewer(viewer.SessionId);
            }
        }
    }

    private async Task<JsonElement> CloseViewerAsync(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync(context, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndViewer(payload.Deserialize(Json.WebRtcSessionRef)!.SessionId);
        }
    }

    private void EndViewer(Guid sessionId)
    {
        if (viewers.TryRemove(sessionId, out var bindingId))
        {
            session.Guard.DismissBinding(bindingId);
        }
    }

    private async Task<JsonElement> SendAsync(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken) =>
        await session.Link.SendAsync(context.Target, PoolPayload.Bytes(payload), default, context.Meta, cancellationToken).ConfigureAwait(false) switch
        {
            EnvelopeOutcome.Ok ok => PoolPayload.Element(ok.Payload),
            EnvelopeOutcome.Failed failed => throw failed.ToException(),
            var outcome => throw new InvalidOperationException($"The envelope outcome {outcome.GetType().Name} is not a known case."),
        };
}
