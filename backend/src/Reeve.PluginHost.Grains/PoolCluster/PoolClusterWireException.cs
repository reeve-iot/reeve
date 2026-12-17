namespace Reeve.PluginHost.Grains.PoolCluster;

public sealed class PoolClusterWireException(string message, Exception? inner = null) : ArgumentException(message, inner);
