namespace Reeve.Infrastructure.Cluster.HostWindow;

public interface IHostWindowCheck
{
    Task DecideAsync(CancellationToken cancellationToken);

    Task RaiseFloorAsync(CancellationToken cancellationToken);

    Task<bool> OtherMembersLiveAsync(CancellationToken cancellationToken);
}
