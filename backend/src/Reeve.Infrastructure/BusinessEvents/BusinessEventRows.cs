namespace Reeve.Infrastructure.BusinessEvents;

internal sealed class BusinessEventRow
{
    public required Guid Id { get; init; }

    public required string Type { get; init; }

    public required string Payload { get; init; }

    public required DateTimeOffset RaisedAtUtc { get; init; }

    public int Attempts { get; init; }

    public DateTimeOffset? NextAttemptAtUtc { get; init; }

    public string[] FailingDomains { get; init; } = [];
}

internal sealed class BusinessEventReceiptRow
{
    public required Guid EventId { get; init; }

    public required string Domain { get; init; }
}
