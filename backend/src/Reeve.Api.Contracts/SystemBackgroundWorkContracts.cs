namespace Reeve.Contracts;

/// <summary>The periodic background work of the home, for the Cluster tab of the system status page.</summary>
public sealed record SystemBackgroundWorkResponse(IReadOnlyList<SystemBackgroundWorkStep> Steps);

/// <summary>One piece of periodic work. The times and the error are kept in memory by the replica that does the work, so they start empty after it moves.</summary>
public sealed record SystemBackgroundWorkStep(
    string Name,
    bool Running,
    DateTimeOffset? LastSuccessAtUtc,
    DateTimeOffset? FailingSinceUtc,
    string? LastError,
    DateTimeOffset? NextDueAtUtc);
