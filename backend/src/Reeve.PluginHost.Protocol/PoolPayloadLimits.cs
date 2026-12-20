namespace Reeve.PluginHost.Protocol;

public static class PoolPayloadLimits
{
    public const int MaxEndpointBodyBytes = 512 * 1024;

    public const int MaxEnvelopeBytes = 1024 * 1024;

    public const int MaxEnvelopeMessageBytes = MaxEnvelopeBytes + 1024 * 1024;
}
