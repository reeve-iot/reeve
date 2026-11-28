namespace Reeve.Application.Generations;

public sealed class ReplicaNotServingException() : InvalidOperationException("This replica is not serving a configuration generation.");
