using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;

namespace Reeve.Application.Devices;

public interface ICommandAssignmentPreflight
{
    Task<IReadOnlyList<RefusedCommandAssignment>> FindRefusedAssignmentsAsync(
        Guid? actorUserId, LogicalDevice device, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default);
}

public sealed record RefusedCommandAssignment(int Index, string Message, string? Code);
