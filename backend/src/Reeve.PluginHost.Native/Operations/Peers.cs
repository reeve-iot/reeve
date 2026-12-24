using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginNative;
using InstanceContracts = Reeve.PluginHost.Protocol.Plugins.InstanceContracts;

namespace Reeve.PluginHost.Native;

internal sealed class PeerOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Answered(NativeOperations.PeerCall, facts => facts.ExposesPeerCalls ? [InstanceContracts.PeerCalls] : []);
        operations.Answered(NativeOperations.DrainCapture, InstanceContracts.Drain);
        operations.Answered(NativeOperations.DrainRestore, InstanceContracts.Drain);
        operations.Handle(NativeOperations.PeersList, (host, _, _) => Task.Run(() => new PeersListResponse([.. Peers(host).GetPeers()])));
        operations.Handle(NativeOperations.PeersInvoke, async (host, request, token) =>
            new PeerResponse(await Peers(host).InvokeAsync(request.PluginTypeId, request.Payload, request.InstanceId, token).ConfigureAwait(false)));
    }

    private static IPeerPluginInvoke Peers(NativeHost host) => host.Service<IPeerPluginInvoke>("peers");
}

internal sealed partial class NativePlugin : IPeerCallHandler, IPluginDrainable
{
    public bool ExposesPeerCalls => type.Table.Facts.ExposesPeerCalls;

    public async Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct) =>
        (await AskAsync(
            NativeOperations.PeerCall,
            new PeerCallRequest(caller.CallerPluginTypeId, caller.CallerInstanceId, payload),
            ct,
            error => error.Code == NativeErrorCodes.PeerFailed ? new PeerInvokeException(error.Message) : NativeFailures.ToException(error)).ConfigureAwait(false)).Result;

    public async Task<byte[]?> CaptureStateAsync(CancellationToken ct) =>
        (await AskAsync(NativeOperations.DrainCapture, Empty.Value, ct).ConfigureAwait(false)).State;

    public Task RestoreStateAsync(byte[] state, CancellationToken ct) =>
        AskAsync(NativeOperations.DrainRestore, new DrainRestoreRequest(state), ct);
}
