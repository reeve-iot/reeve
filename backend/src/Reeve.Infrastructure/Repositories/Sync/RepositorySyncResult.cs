using Orleans;
using Reeve.Application.Repositories;

namespace Reeve.Infrastructure.Repositories.Sync;

[GenerateSerializer, Immutable, Alias("reeve.repositories.RepositorySyncResult")]
public abstract record RepositorySyncResult
{
    private RepositorySyncResult()
    {
    }

    public string? FailureMessage => this switch
    {
        Failed failed => failed.Message,
        Refused refused => refused.Message,
        _ => null,
    };

    public void ThrowIfNotSynced(Func<Exception> notFound)
    {
        switch (this)
        {
            case NotFound:
                throw notFound();
            case Failed failed:
                throw new RepositorySyncFailedException(failed.Message);
            case Refused refused:
                throw new InvalidOperationException(refused.Message);
        }
    }

    [GenerateSerializer, Immutable, Alias("reeve.repositories.RepositorySyncResult.Synced")]
    public sealed record Synced : RepositorySyncResult;

    [GenerateSerializer, Immutable, Alias("reeve.repositories.RepositorySyncResult.NotFound")]
    public sealed record NotFound : RepositorySyncResult;

    [GenerateSerializer, Immutable, Alias("reeve.repositories.RepositorySyncResult.Failed")]
    public sealed record Failed([property: Id(0)] string Message) : RepositorySyncResult;

    [GenerateSerializer, Immutable, Alias("reeve.repositories.RepositorySyncResult.Refused")]
    public sealed record Refused([property: Id(0)] string Code, [property: Id(1)] string Message) : RepositorySyncResult;
}
