namespace Reeve.Application.Abstractions;

public sealed record FlowPlacement(ReplicaProcess? Owner, TimeSpan SubmitTimeout, bool Roaming = false);

public enum FlowOwnerChange
{
    Changed,

    OwnedByAnother,

    Gone,
}
