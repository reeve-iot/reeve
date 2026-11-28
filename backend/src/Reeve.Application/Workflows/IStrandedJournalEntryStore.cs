namespace Reeve.Application.Workflows;

public sealed record StrandedJournalEntry
{
    public required Guid EntryId { get; init; }

    public required Guid ExecutionId { get; init; }

    public required WorkflowExecutionStateStatus StateStatus { get; init; }

    public string? FailureReason { get; init; }

    public required DateTimeOffset OpenedAtUtc { get; init; }
}

public interface IStrandedJournalEntryStore
{
    Task<IReadOnlyList<StrandedJournalEntry>> FindStrandedAsync(
        DateTimeOffset openedBefore, int maxBatch, CancellationToken cancellationToken = default);
}
