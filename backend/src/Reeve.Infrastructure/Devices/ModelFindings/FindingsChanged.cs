namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed record FindingsChanged(IReadOnlyList<Guid> DeviceIds);
