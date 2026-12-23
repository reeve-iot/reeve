using Reeve.Application.Generations;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class DatabaseWorkloadSettingsSource(IConfigView<WorkloadSettingsSnapshot> view) : IWorkloadOrchestratorSettingsSource
{
    public ValueTask<WorkloadOrchestratorSettings> GetAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(view.Current.Library);
}
