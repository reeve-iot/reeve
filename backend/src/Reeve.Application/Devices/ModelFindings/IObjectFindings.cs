namespace Reeve.Application.Devices.ModelFindings;

public interface IObjectFindings
{
    Task LockAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<FindingObject>> SettleAsync(IReadOnlyCollection<FindingObject> objects,
        IReadOnlyCollection<DeviceReference> references, DateTimeOffset now, CancellationToken cancellationToken);
}
