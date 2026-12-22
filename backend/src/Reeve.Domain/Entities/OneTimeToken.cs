namespace Reeve.Domain.Entities;

public sealed class OneTimeToken
{
    public required string KeyHash { get; init; }

    public required string Purpose { get; init; }

    public required byte[] Payload { get; init; }

    public int Attempts { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}
