using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

public sealed class RegisterPushDeviceRequest
{
    [Required][StringLength(50)] public required string Platform { get; init; }
    [Required][StringLength(500)] public required string Token { get; init; }
}

public sealed class PushDeviceResponse
{
    public required Guid Id { get; init; }
    public required string Platform { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastSeenAt { get; init; }
}
