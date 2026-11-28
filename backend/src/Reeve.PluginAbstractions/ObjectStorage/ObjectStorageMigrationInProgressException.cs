namespace Reeve.PluginAbstractions.ObjectStorage;

/// <summary>Thrown by <see cref="IObjectStorage"/> WRITES while a backend migration runs; reads stay available
/// against the source backend throughout. Transient — the migration is admin-driven and bounded.</summary>
public sealed class ObjectStorageMigrationInProgressException : InvalidOperationException
{
    public ObjectStorageMigrationInProgressException()
        : base("Object storage is currently migrating between backends; writes are temporarily blocked.")
    {
        IsActiveMigrationRefusal = true;
    }

    public ObjectStorageMigrationInProgressException(string message) : base(message)
    {
    }

    public ObjectStorageMigrationInProgressException(string message, Exception inner) : base(message, inner)
    {
    }

    internal bool IsActiveMigrationRefusal { get; }
}
