namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal interface IStorageSwitchStarter
{
    Task StartAsync(CancellationToken ct);
}
