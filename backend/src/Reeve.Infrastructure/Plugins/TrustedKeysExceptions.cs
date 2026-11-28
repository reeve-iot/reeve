namespace Reeve.Infrastructure.Plugins;

public sealed class TrustedKeysNotReadException()
    : Exception("The managed trusted signing keys have not been read yet.");
