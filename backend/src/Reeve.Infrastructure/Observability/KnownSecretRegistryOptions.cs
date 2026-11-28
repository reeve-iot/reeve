namespace Reeve.Infrastructure.Observability;

public sealed class KnownSecretRegistryOptions
{
    public int MinimumLength { get; set; } = 8;
    public TimeSpan RotationRetention { get; set; } = TimeSpan.FromHours(24);
    public int MaximumValues { get; set; } = 20_000;
    public long MaximumMemoryBytes { get; set; } = 32L * 1024 * 1024;
    public int MaximumObservedValueBytes { get; set; } = 16 * 1024;
}
