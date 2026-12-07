namespace Reeve.Contracts.Devices.Requests;

public sealed record ReorderPrioritiesRequest(IReadOnlyList<Guid> OrderedSourceIds);
