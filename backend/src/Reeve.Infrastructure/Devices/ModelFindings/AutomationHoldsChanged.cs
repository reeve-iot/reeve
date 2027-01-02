namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed record AutomationHoldsChanged(IReadOnlyList<Guid> AutomationIds, IReadOnlyList<Guid> Resumed, DateTimeOffset AtUtc);
