namespace Reeve.PluginObservation;

public sealed record ObservationReplayReport(
    string PluginTypeId,
    int FramesReplayed,
    int FramesReplicated,
    int ObservationsDelivered,
    int ObservationsFailed,
    string? FollowerEffect,
    JsonDifference? Difference,
    string? CheckpointProblem)
{
    public bool Replicated => FramesReplicated > 0 && ObservationsDelivered >= FramesReplicated;

    public bool Passed => FollowerEffect is null && Difference is null && CheckpointProblem is null && Replicated;
}

public enum ObservationReplayFailure
{
    Unusable,
    ContractViolation,
}

public sealed class ObservationReplayException(string message, ObservationReplayFailure failure) : Exception(message)
{
    public ObservationReplayFailure Failure { get; } = failure;

    internal static ObservationReplayException Unusable(string message) => new(message, ObservationReplayFailure.Unusable);

    internal static ObservationReplayException Violation(string message) =>
        new(message, ObservationReplayFailure.ContractViolation);
}
