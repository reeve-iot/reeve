namespace Reeve.Application.Abstractions;

public sealed record FlowPlacement(ReplicaProcess? Owner, TimeSpan SubmitTimeout);

public enum FlowOwnerChange
{
    Changed,

    OwnedByAnother,

    Gone,
}
