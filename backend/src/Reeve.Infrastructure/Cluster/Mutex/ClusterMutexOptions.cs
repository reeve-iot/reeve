using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cluster.Mutex;

public sealed class ClusterMutexOptions
{
    public const string SectionName = "ClusterMutex";

    public TimeSpan TimeToLive { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan RenewInterval { get; set; } = TimeSpan.FromSeconds(10);
}

public sealed class ClusterMutexOptionsValidator(IOptions<ClusterOptions> cluster) : IValidateOptions<ClusterMutexOptions>
{
    public ValidateOptionsResult Validate(string? name, ClusterMutexOptions options)
    {
        if (options.RenewInterval <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail($"{ClusterMutexOptions.SectionName}:{nameof(ClusterMutexOptions.RenewInterval)} must be positive.");
        }

        if (!cluster.TryRead(out var clusterOptions))
        {
            return ValidateOptionsResult.Skip;
        }

        var margin = clusterOptions.SafetyMargin;
        if (options.TimeToLive - margin < options.RenewInterval * 2)
        {
            return ValidateOptionsResult.Fail(
                $"{ClusterMutexOptions.SectionName}:{nameof(ClusterMutexOptions.TimeToLive)} ({options.TimeToLive}) minus the cluster SafetyMargin ({margin}) " +
                $"must allow two renewals at {ClusterMutexOptions.SectionName}:{nameof(ClusterMutexOptions.RenewInterval)} ({options.RenewInterval}).");
        }

        return ValidateOptionsResult.Success;
    }
}
