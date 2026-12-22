namespace Reeve.Infrastructure.BackendCluster;

public sealed class BackendSiloNoAddressException(string message) : InvalidOperationException(message);
