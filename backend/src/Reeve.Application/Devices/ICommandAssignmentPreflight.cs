using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices;

public interface ICommandAssignmentPreflight
{
    Task<IReadOnlyList<RefusedCommandAssignment>> FindRefusedAssignmentsAsync(
        Guid? actorUserId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default);
}

public sealed record RefusedCommandAssignment(int Index, string Message, string? Code);
