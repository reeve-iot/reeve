namespace Reeve.Domain.Entities;

public sealed class TriggerMark
{
    public const int SubjectMaxLength = 100;

    private TriggerMark()
    {
    }

    public Guid TriggerId { get; private set; }

    public string Subject { get; private set; } = null!;

    public DateTimeOffset AtUtc { get; private set; }
}
