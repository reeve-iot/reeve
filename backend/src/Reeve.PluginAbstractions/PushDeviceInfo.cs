namespace Reeve.PluginAbstractions;

public sealed class PushDeviceInfo
{
    public required Guid Id { get; init; }
    public required string Platform { get; init; }
    public required string Token { get; init; }
}
