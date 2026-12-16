namespace Reeve.Application.Abstractions;

public sealed record OwnerKey(string Kind, string Key);

public sealed record OwnerBudget(TimeSpan Answer, TimeSpan Take, TimeSpan OwnerWait);

public enum OwnerNotRunReason
{
    NoOwner,
    NotTaken,
    TooLarge,
}

public enum OwnerUnconfirmedReason
{
    NoAnswer,
    Fault,
}

public abstract record OwnerAnswer
{
    private OwnerAnswer()
    {
    }

    public sealed record Ran(string Reply) : OwnerAnswer;

    public sealed record NotRun(OwnerNotRunReason Reason) : OwnerAnswer;

    public sealed record Unconfirmed(OwnerUnconfirmedReason Reason) : OwnerAnswer;
}

public interface IOwnerRouter
{
    TimeSpan SendOverhead { get; }

    Task<OwnerAnswer> AskOwnerAsync(OwnerKey key, string kind, string payload, OwnerBudget budget, CancellationToken cancellationToken);
}
