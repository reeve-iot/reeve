namespace Reeve.Application;

public sealed class DuplicateResourceException(string message) : Exception(message);
