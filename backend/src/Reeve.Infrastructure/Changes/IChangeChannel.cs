namespace Reeve.Infrastructure.Changes;

public interface IChangeChannel
{
    Task PublishAsync(ChangeSet changes, CancellationToken ct);
}
