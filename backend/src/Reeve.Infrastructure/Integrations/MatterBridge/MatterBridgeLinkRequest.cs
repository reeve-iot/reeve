using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public enum MatterBridgeLinkVerb
{
    OpenWindow,
    RotateCode,
    RemoveFabric,
    Rebuild,
}

public enum MatterBridgeLinkResult
{
    Confirmed,
    NotConnected,
    Unconfirmed,
}

public sealed record MatterBridgeLinkRequest(MatterBridgeLinkVerb Verb, int FabricIndex = 0);

public sealed record MatterBridgeLinkAnswer(MatterBridgeLinkResult Result, MatterBridgeCommissioningState? State = null);
