namespace Reeve.PluginHost.Cluster;

public sealed class PoolSiloRefusedException(string message) : InvalidOperationException(message);
