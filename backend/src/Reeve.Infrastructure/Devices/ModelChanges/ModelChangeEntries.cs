using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal sealed class ModelChangeEntries
{
    private readonly HashSet<ChangeEntry> entries = [];

    public void Automation(Guid id) => entries.Add(new ChangeEntry("automation", id.ToString()));

    public void Helper(Guid id) => entries.Add(new ChangeEntry("helper", id.ToString()));

    public void Device(Guid id) => entries.Add(new ChangeEntry("device", id.ToString()));

    public void Exposure(Guid deviceId) => entries.Add(new ChangeEntry("matter_bridge", deviceId.ToString()));

    public Task AppendAsync(IDbContextTransaction committing, IChangeLog changeLog, CancellationToken cancellationToken) =>
        ConfigWrite.AppendBeforeCommitAsync(committing, changeLog, [.. entries], cancellationToken);
}
