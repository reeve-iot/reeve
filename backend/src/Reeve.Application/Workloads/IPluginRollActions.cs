using Reeve.Contracts.Workloads;

namespace Reeve.Application.Workloads;

public interface IPluginRollActions
{
    Task<PluginRollActionResult> ReadAsync(Guid intentId, CancellationToken cancellationToken);

    Task<PluginRollActionResult> RetryAsync(Guid intentId, Guid haltId, Guid actorUserId, CancellationToken cancellationToken);

    Task<PluginRollActionResult> GiveUpAsync(Guid intentId, Guid actorUserId, CancellationToken cancellationToken);
}

public enum PluginRollActionStatus
{
    Ok,
    NotFound,
    Conflict,
}

public sealed record PluginRollActionResult
{
    public required PluginRollActionStatus Status { get; init; }

    public required string Message { get; init; }

    public PluginRollResponse? Roll { get; init; }

    public Guid? CurrentHaltId { get; init; }

    public DateTimeOffset? NotBeforeUtc { get; init; }

    public static PluginRollActionResult NotFound(string message) =>
        new() { Status = PluginRollActionStatus.NotFound, Message = message };

    public static PluginRollActionResult Conflict(string message, PluginRollResponse? roll = null) =>
        new() { Status = PluginRollActionStatus.Conflict, Message = message, Roll = roll, CurrentHaltId = roll?.HaltId };
}
