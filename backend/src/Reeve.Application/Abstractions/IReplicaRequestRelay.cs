namespace Reeve.Application.Abstractions;

public sealed record ReplicaProcess(string ReplicaId, Guid ProcessId);

public abstract record ReplicaRelayOutcome
{
    private ReplicaRelayOutcome()
    {
    }

    public sealed record Answered(string Reply) : ReplicaRelayOutcome;

    public sealed record TargetGone : ReplicaRelayOutcome;

    public sealed record NotTaken : ReplicaRelayOutcome;

    public sealed record NoAnswer : ReplicaRelayOutcome;

    public sealed record Failed : ReplicaRelayOutcome;
}

public interface IReplicaRequestRelay
{
    ReplicaProcess Local { get; }

    bool IsStopping { get; }

    TimeSpan SendOverhead { get; }

    int MaxPayloadBytes { get; }

    int RequestSize(string kind, string payload, bool processAddressed);

    int AnswerSize(string payload);

    Task<IReadOnlyList<string>> ListLivePeersAsync();

    Task<ReplicaRelayOutcome> SendAsync(
        ReplicaProcess target, string kind, string payload, TimeSpan answerBudget, CancellationToken cancellationToken);

    Task<ReplicaRelayOutcome> SendAsync(
        ReplicaProcess target, string kind, string payload, TimeSpan answerBudget, TimeSpan takeBudget, CancellationToken cancellationToken);

    Task<ReplicaRelayOutcome> SendWithoutRosterAsync(
        ReplicaProcess target, string kind, string payload, TimeSpan answerBudget, TimeSpan takeBudget, CancellationToken cancellationToken);

    Task<ReplicaRelayOutcome> SendToReplicaAsync(
        string replicaId, string kind, string payload, TimeSpan answerBudget, CancellationToken cancellationToken);

    Task<ReplicaRelayOutcome> SendToReplicaAsync(
        string replicaId, string kind, string payload, TimeSpan answerBudget, TimeSpan takeBudget, CancellationToken cancellationToken);

    Task<ReplicaRelayOutcome> SendToOwnerAsync(
        string ownedKind, string key, string kind, string payload, TimeSpan answerBudget, CancellationToken cancellationToken);

    IDisposable Handle(string kind, Func<string, CancellationToken, Task<string>> handler);
}
