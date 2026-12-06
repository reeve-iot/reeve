namespace Reeve.PluginHost.Protocol.Frames;

public enum PoolFrameKind : byte
{
    Hello = 1,
    HelloAck = 2,
    Request = 3,
    Response = 4,
    Cancel = 5,
    Heartbeat = 6,
}
