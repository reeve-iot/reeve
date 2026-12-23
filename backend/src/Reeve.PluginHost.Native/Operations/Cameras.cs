using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginNative;
using InstanceContracts = Reeve.PluginHost.Protocol.Plugins.InstanceContracts;

namespace Reeve.PluginHost.Native;

internal sealed class CameraOperations : OperationGroup
{
    public override void Register(OperationRegistry operations) =>
        operations.Answered(NativeOperations.CameraMediaOrigin, InstanceContracts.CameraMedia);
}

internal sealed partial class NativePlugin : ICameraMediaSource
{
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
}
