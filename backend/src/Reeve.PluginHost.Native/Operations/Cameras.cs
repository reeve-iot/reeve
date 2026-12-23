using System.Collections.Concurrent;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginNative;
using InstanceContracts = Reeve.PluginHost.Protocol.Plugins.InstanceContracts;

namespace Reeve.PluginHost.Native;

internal sealed class CameraOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Answered(NativeOperations.CameraMediaOrigin, InstanceContracts.CameraMedia);
        operations.Answered(NativeOperations.CameraPlaneIngest, InstanceContracts.CameraPlaneIngest);
        operations.Answered(NativeOperations.CameraCanNegotiate);
        operations.Answered(NativeOperations.CameraSessionOpen, InstanceContracts.CameraWebRtc);
        operations.Answered(NativeOperations.CameraSessionSignal);
        operations.Answered(NativeOperations.CameraSessionClose);
        operations.Handle(NativeOperations.CameraSignal, (host, request, token) => host.Plugin!.RaiseCameraSignalAsync(request, token));
    }
}

internal sealed partial class NativePlugin : ICameraMediaSource, ICameraPlaneIngestSource, ICameraWebRtcSource
{
    private readonly ConcurrentDictionary<Guid, ICameraSignalSink> viewers = new();

    public async ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(string deviceSourceId, CancellationToken cancellationToken = default)
    {
        var answer = await AskAsync(NativeOperations.CameraMediaOrigin, new CameraSourceRequest(deviceSourceId), cancellationToken).ConfigureAwait(false);
        return answer.Origin is { } origin
            ? new CameraMediaOrigin(origin.BaseUri, origin.SnapshotPath, origin.MseStreamPath, origin.Headers)
            {
                EventSnapshotPathTemplate = origin.EventSnapshotPathTemplate,
                EventClipPathTemplate = origin.EventClipPathTemplate,
            }
            : null;
    }

    public async ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(string deviceSourceId, CancellationToken cancellationToken = default)
    {
        var answer = await AskAsync(NativeOperations.CameraPlaneIngest, new CameraSourceRequest(deviceSourceId), cancellationToken).ConfigureAwait(false);
        return answer.Ingest switch
        {
            null => null,
            { Kind: CameraPlaneIngestKind.HostNegotiated } => CameraPlaneIngest.HostNegotiated,
            { Address: { } address } pull => CameraPlaneIngest.Pull(address, pull.Username, pull.Password),
            _ => throw new InvalidOperationException("The plugin answered an ingest of the kind Pull without 'address'."),
        };
    }

    public async ValueTask<bool> CanNegotiateAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        !type.Answers(NativeOperations.CameraCanNegotiate)
        || (await AskAsync(NativeOperations.CameraCanNegotiate, new CameraSourceRequest(deviceSourceId), cancellationToken).ConfigureAwait(false)).CanNegotiate;

    public async ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(string deviceSourceId, CameraWebRtcSessionOptions options, ICameraSignalSink sink, CancellationToken cancellationToken = default)
    {
        var session = new CameraSession(this, Guid.NewGuid());
        var opened = false;
        viewers[session.Id] = sink;
        try
        {
            var answer = await AskAsync(
                NativeOperations.CameraSessionOpen,
                new CameraSessionOpenRequest(deviceSourceId, session.Id),
                cancellationToken,
                late: given => CloseLate(session, given)).ConfigureAwait(false);
            opened = answer.Opened;
            return opened ? CameraWebRtcOpening.Open(session) : new CameraWebRtcOpening(null, answer.Reason, answer.Detail);
        }
        finally
        {
            if (!opened)
            {
                viewers.TryRemove(session.Id, out _);
            }
        }
    }

    public Task RaiseCameraSignalAsync(CameraSignalRequest request, CancellationToken cancellationToken) =>
        viewers.TryGetValue(request.SessionId, out var viewer) ? viewer.RaiseAsync(request.Signal, cancellationToken).AsTask() : Task.CompletedTask;

    private static void CloseLate(CameraSession session, CameraSessionOpenResponse answer)
    {
        if (answer.Opened)
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private sealed class CameraSession(NativePlugin plugin, Guid id) : ICameraWebRtcSession
    {
        public Guid Id => id;

        public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default) =>
            await plugin.AskAsync(NativeOperations.CameraSessionSignal, new CameraSignalRequest(id, signal), cancellationToken).ConfigureAwait(false);

        public async ValueTask DisposeAsync()
        {
            plugin.viewers.TryRemove(id, out _);
            try
            {
                await plugin.AskWithinAsync(NativeOperations.CameraSessionClose, new CameraSessionCloseRequest(id), PoolDeadlines.Call).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
