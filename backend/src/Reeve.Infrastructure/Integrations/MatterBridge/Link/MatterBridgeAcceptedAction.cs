namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal static class MatterBridgeAcceptedAction
{
    internal const string UnconfirmedReason = "Unconfirmed";
    internal const string UnconfirmedMessage = "No confirmation in time. Check the device before you repeat.";

    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
}
