using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Reload;

namespace NativePluginTwin;

public sealed partial class TwinPlugin : IPeerCallHandler, IPluginDrainable
{
    private static readonly Guid Peer = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private byte[]? drained;

    public async Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct)
    {
        switch (payload)
        {
            case "refuse":
                throw new PeerInvokeException("Not today.");
            case "broken":
                throw new InvalidOperationException("The answer is lost.");
            case "onward":
                return await Peers().InvokeAsync("next", "from a call", null, ct);
            case "own time":
                return await OnItsOwnAsync(() => Peers().InvokeAsync("next", "from the instance", null, CancellationToken.None));
            case "one of them":
                return await Peers().InvokeAsync("next", "for one", Peer, ct);
            case "list":
                return string.Join(",", Peers().GetPeers().Select(peer => $"{peer.PluginTypeId}={peer.InstanceId}"));
            case "signal":
                await lastViewer!.RaiseAsync(new CameraSignal(CameraSignalKind.End, Reason: "on its own", EndReason: CameraEndReason.HungUp), CancellationToken.None);
                return "signalled";
            case var ask when ask.StartsWith("ask:", StringComparison.Ordinal):
                return await AskAsync(ask["ask:".Length..], ct);
            default:
                return $"{caller.CallerPluginTypeId}|{caller.CallerInstanceId}|{payload}";
        }
    }

    public Task<byte[]?> CaptureStateAsync(CancellationToken ct) =>
        drained is [0xFE] ? throw new InvalidOperationException("The state is lost.") : Task.FromResult(drained);

    public Task RestoreStateAsync(byte[] state, CancellationToken ct)
    {
        if (state is [0xFF])
        {
            throw new ArgumentException("The state is of another version.");
        }

        drained = state;
        return Task.CompletedTask;
    }

    private async Task<string> AskAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        try
        {
            return await Peers().InvokeAsync(pluginTypeId, "asked", null, cancellationToken);
        }
        catch (PeerPluginAmbiguousException ambiguous)
        {
            return $$"""PEER_AMBIGUOUS {{ambiguous.Message}} {"matchCount":{{ambiguous.MatchCount}},"pluginTypeId":"{{ambiguous.PluginTypeId}}"}""";
        }
        catch (PluginPermissionDeniedException denied)
        {
            return $$"""PERMISSION_DENIED {{denied.Message}} {"permission":"{{denied.Code}}"}""";
        }
        catch (Exception exception)
        {
            var code = exception switch
            {
                PeerPluginNotAvailableException => "PEER_NOT_AVAILABLE",
                PeerInvokeException => "PEER_FAILED",
                ArgumentException => "INVALID_ARGUMENT",
                TimeoutException => "TIMEOUT",
                _ => "FAILED",
            };
            return $"{code} {exception.Message}";
        }
    }

    private static Task<string> OnItsOwnAsync(Func<Task<string>> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work, CancellationToken.None);
        }
    }

    private IPeerPluginInvoke Peers() => host.TryGet<IPeerPluginInvoke>() ?? throw new InvalidOperationException("The peers are not granted.");
}
