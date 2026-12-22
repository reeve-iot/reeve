using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins.DemoContent;

namespace Reeve.Infrastructure.Plugins;

public interface IDemoContentSeedRuns
{
    Task<DemoContentSeedStatusResponse> StartAsync(DemoContentTarget target, CancellationToken cancellationToken);

    Task<DemoContentSeedStatusResponse> GetLatestAsync(CancellationToken cancellationToken);
}

public sealed class DemoContentSeedRuns(IBackendCluster cluster, TimeProvider time) : IDemoContentSeedRuns
{
    internal static readonly TimeSpan ReportedFor = TimeSpan.FromHours(24);

    private IDemoContentGrain Grain => cluster.Grains.GetGrain<IDemoContentGrain>(IDemoContentGrain.Home);

    public async Task<DemoContentSeedStatusResponse> StartAsync(DemoContentTarget target, CancellationToken cancellationToken) =>
        ToStatus(await Grain.StartAsync(target).WaitAsync(cancellationToken).ConfigureAwait(false));

    public async Task<DemoContentSeedStatusResponse> GetLatestAsync(CancellationToken cancellationToken)
    {
        var latest = await Grain.GetLatestAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        return latest is null || time.GetUtcNow() - latest.StartedAt > ReportedFor
            ? new DemoContentSeedStatusResponse(null, DemoContentSeedStates.None)
            : ToStatus(latest);
    }

    private static DemoContentSeedStatusResponse ToStatus(DemoContentRun run) => new(
        run.RunId.ToString(),
        run.State switch
        {
            DemoContentRunState.Queued => DemoContentSeedStates.Queued,
            DemoContentRunState.Running => DemoContentSeedStates.Running,
            DemoContentRunState.Succeeded => DemoContentSeedStates.Succeeded,
            _ => DemoContentSeedStates.Failed,
        },
        run.Outcome,
        run.Detail,
        run.DeviceCount);
}
