using System.Net;

namespace Reeve.PluginHost.Cluster;

public sealed class PoolBackendException : IOException
{
    public PoolBackendException(string message)
        : base(message)
    {
    }

    public PoolBackendException(HttpStatusCode status, string route)
        : base($"The backend answered HTTP {(int)status} to {route}.")
    {
        Status = status;
    }

    public HttpStatusCode? Status { get; }
}

public sealed class PoolTokenRevokedException()
    : InvalidOperationException("The backend refused the pool's token: it was revoked, rotated, or its pool was deleted.");
