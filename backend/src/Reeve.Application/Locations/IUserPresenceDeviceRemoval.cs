namespace Reeve.Application.Locations;

public interface IUserPresenceDeviceRemoval
{
    Task<IReadOnlyList<Guid>> RemoveInTransactionAsync(Guid userId, CancellationToken cancellationToken);

    Task AnnounceRemovedAsync(IReadOnlyList<Guid> logicalDeviceIds, CancellationToken cancellationToken);
}
