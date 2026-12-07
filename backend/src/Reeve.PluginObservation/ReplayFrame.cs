namespace Reeve.PluginObservation;

public sealed record ReplayFrame(string Kind, string MessageId, long ReceivedAtMs, string PayloadJson);
