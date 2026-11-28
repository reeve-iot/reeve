using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Cluster;

public sealed class CoordinationOptions
{
    public const string SectionName = "Coordination";

    public bool? Clustered { get; init; }

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan PeerGrace { get; init; } = TimeSpan.FromMinutes(3);

    public TimeSpan MissingReplicaWindow { get; init; } = TimeSpan.FromHours(24);

    public TimeSpan BootStateRetention { get; init; } = TimeSpan.FromDays(7);
}

public sealed class CoordinationOptionsValidator : IValidateOptions<CoordinationOptions>
{
    public ValidateOptionsResult Validate(string? name, CoordinationOptions options)
    {
        if (options.HeartbeatInterval <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail("Coordination timings must be positive.");
        }

        if (options.BootStateRetention < TimeSpan.FromDays(1) || options.BootStateRetention > TimeSpan.FromDays(3650))
            return ValidateOptionsResult.Fail("Coordination:BootStateRetention must be between 1 and 3650 days.");

        if (options.MissingReplicaWindow < TimeSpan.FromMinutes(5) || options.MissingReplicaWindow > options.BootStateRetention)
            return ValidateOptionsResult.Fail("Coordination:MissingReplicaWindow must be at least 5 minutes and no longer than Coordination:BootStateRetention.");

        if (options.PeerGrace <= options.HeartbeatInterval)
        {
            return ValidateOptionsResult.Fail(
                $"Coordination:{nameof(CoordinationOptions.PeerGrace)} ({options.PeerGrace}) must be greater than " +
                $"Coordination:{nameof(CoordinationOptions.HeartbeatInterval)} ({options.HeartbeatInterval}).");
        }

        return ValidateOptionsResult.Success;
    }
}
