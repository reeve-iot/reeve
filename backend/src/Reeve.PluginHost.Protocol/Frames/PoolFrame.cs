namespace Reeve.PluginHost.Protocol.Frames;

public readonly record struct PoolFrame(PoolFrameKind Kind, ReadOnlyMemory<byte> Payload);
