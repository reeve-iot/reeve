namespace Reeve.PluginHost.Protocol.Session;

public enum PoolSessionEnd
{
    Closed,
    PeerClosed,
    LivenessLost,
    ProtocolError,
}
