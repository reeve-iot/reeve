using NSubstitute;
using Reeve.Infrastructure.Applications;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class PoolPythonSetting
{
    public static void Set(IWorkloadInstanceRepository workloads, Guid applicationId, string? setting)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), applicationId, PluginPoolApplication.TypeId, "pool", DateTimeOffset.UnixEpoch);
        row.SetResolvedParameters(
            setting is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["python"] = setting },
            DateTimeOffset.UnixEpoch);
        workloads.ListByPluginInstanceAsync(applicationId, Arg.Any<CancellationToken>()).Returns([row]);
    }
}
