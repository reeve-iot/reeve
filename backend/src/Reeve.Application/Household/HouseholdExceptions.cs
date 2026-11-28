namespace Reeve.Application.Household;

public sealed class RoomNotFoundException(Guid roomId) : Exception($"Room '{roomId}' was not found.")
{
    public Guid RoomId { get; } = roomId;
}

public sealed class HomeNotConfiguredException()
    : Exception("The primary home has not been configured yet. Complete the onboarding flow first.");

