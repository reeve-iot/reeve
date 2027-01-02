namespace Reeve.Application.Locations;

public interface IUserPresenceDeviceRemoval
{
    Task RemoveInTransactionAsync(Guid userId, CancellationToken cancellationToken);
}
