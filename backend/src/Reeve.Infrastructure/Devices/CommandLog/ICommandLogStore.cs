using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.CommandLog;

public interface ICommandLogStore
{
    Task StoreAsync(IReadOnlyList<DeviceCommandLog> rows, CancellationToken cancellationToken);
}
