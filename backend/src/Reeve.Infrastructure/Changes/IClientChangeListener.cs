namespace Reeve.Infrastructure.Changes;

public interface IClientChangeListener
{
    void Changed(IReadOnlyCollection<Change> changes);

    Task MissedAsync(CancellationToken ct);
}
