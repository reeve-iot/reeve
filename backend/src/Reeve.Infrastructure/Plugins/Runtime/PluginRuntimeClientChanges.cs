using Microsoft.Extensions.Hosting;
using Reeve.Api.Contracts.Changes;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.Plugins.Runtime;

public sealed class PluginRuntimeClientChanges(PluginRuntimeRecords records, IEnumerable<IClientChangeListener> clients) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        records.InstanceStatusChanged += StatusChanged;
        records.Changed += TypeChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        records.InstanceStatusChanged -= StatusChanged;
        records.Changed -= TypeChanged;
        return Task.CompletedTask;
    }

    private void StatusChanged(InstanceRecord record) => Tell(new Change(ChangeKind.PluginInstance, record.InstanceId));

    private void TypeChanged(string pluginTypeId) => Tell(new Change(ChangeKind.PluginType));

    private void Tell(Change change)
    {
        foreach (var client in clients)
        {
            client.Changed([change]);
        }
    }
}
