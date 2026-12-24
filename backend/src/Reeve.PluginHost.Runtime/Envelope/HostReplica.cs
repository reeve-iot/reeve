namespace Reeve.PluginHost.Envelope;

internal sealed record HostReplica(string ReplicaId, string Incarnation, string? EgressProxyAddress);
