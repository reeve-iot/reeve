namespace Reeve.Infrastructure.Startup;

public sealed class StartRefusedException(string message) : Exception(message);
