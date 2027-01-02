namespace Reeve.Application.Locations;

public interface IUserPresenceDeviceRemoval
{
    Task EnsureRemovableAsync(Guid userId, CancellationToken cancellationToken);
}
