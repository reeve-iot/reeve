using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost.Link;

internal sealed record LinkLimits(int HeaderBytes, int PayloadBytes, int Calls, long CallBytes)
{
    public static LinkLimits None { get; } = new(LinkFrame.MaxBytes, LinkFrame.MaxBytes, int.MaxValue, long.MaxValue);

    public static LinkLimits OfPlugin { get; } = new(128 << 10, PoolPayloadLimits.MaxEnvelopeMessageBytes, 4096, 64 << 20);
}
