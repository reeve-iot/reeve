namespace Reeve.Application.Devices.ModelFindings;

public enum HoldSettling { PlaceOnly, PlaceAndLift }

public sealed record AutomationHoldFact(string Reason, string? Detail);

public abstract record HoldChange(Guid AutomationId, string Name, DateTimeOffset AtUtc)
{
    public sealed record Stopped(Guid AutomationId, string Name, DateTimeOffset AtUtc, IReadOnlyList<AutomationHoldFact> Holds)
        : HoldChange(AutomationId, Name, AtUtc);

    public sealed record Reworded(Guid AutomationId, string Name, DateTimeOffset AtUtc, IReadOnlyList<AutomationHoldFact> Holds)
        : HoldChange(AutomationId, Name, AtUtc);

    public sealed record Resumed(Guid AutomationId, string Name, DateTimeOffset AtUtc, IReadOnlyList<string> LiftedReasons)
        : HoldChange(AutomationId, Name, AtUtc);
}
