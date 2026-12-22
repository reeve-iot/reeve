using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPathsStep(IMediaPlanePathSweep sweep) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop) =>
        (await sweep.SweepAsync(stop).ConfigureAwait(false)).Pending ? new StepOutcome.MoreToDo() : new StepOutcome.Done();
}
