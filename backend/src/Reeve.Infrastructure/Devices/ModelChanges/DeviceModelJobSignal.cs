using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed partial class DeviceModelJobSignal(IBackendCluster cluster, ILogger<DeviceModelJobSignal> logger) : IDeviceModelJobSignal
{
    public void Pulse()
    {
        _ = AskForRunAsync(DeviceModelJobsStep.Name);
        _ = AskForRunAsync(DeviceRedescribeStep.Name);
    }

    private async Task AskForRunAsync(string step)
    {
        try
        {
            await cluster.Grains.GetGrain<IMaintenanceGrain>(0).StartNowAsync(step).ConfigureAwait(false);
        }
        catch (WorkflowHostStartingException)
        {
        }
        catch (Exception exception)
        {
            LogRunNotAsked(logger, exception, step);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The background step {Step} could not be asked to run. Its jobs are saved, and it takes them up with the next job, or when the background work starts again.")]
    private static partial void LogRunNotAsked(ILogger logger, Exception exception, string step);
}
