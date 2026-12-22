using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class PrepareStorageSwitchHandler(ObjectStorageStateCache states)
    : IReplicaRequestHandler<PrepareStorageSwitch, StorageSwitchReadiness>
{
    public async Task<StorageSwitchReadiness> HandleAsync(PrepareStorageSwitch request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            await states.ReloadAsync(ct).ConfigureAwait(false);
            if (request is { Folder: { } folder, MarkerName: { } markerName })
            {
                var marker = Path.Combine(folder, markerName);
                if (!File.Exists(marker))
                {
                    return new StorageSwitchReadiness.CannotRead(
                        $"the folder '{folder}' is missing or unreadable there, or is not the folder the other replicas use");
                }

                await File.ReadAllTextAsync(marker, ct).ConfigureAwait(false);
            }

            return new StorageSwitchReadiness.Ready();
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            return new StorageSwitchReadiness.CannotRead(exception.Message);
        }
    }
}
