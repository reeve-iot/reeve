namespace Reeve.Application.Generations;

public sealed class ReplicaNotServingException() : InvalidOperationException("This replica is not serving a configuration generation.");

public sealed class ConfigurationNotLoadedException(string configuration)
    : InvalidOperationException($"The configuration {configuration} is not loaded on this replica yet. Try again in a few seconds.");
