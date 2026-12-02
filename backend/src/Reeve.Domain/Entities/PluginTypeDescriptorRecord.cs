namespace Reeve.Domain.Entities;

public sealed class PluginTypeDescriptorRecord
{
    public required string PoolId { get; init; }

    public required string PluginTypeId { get; init; }

    public required string AssemblySha256 { get; init; }

    public required string Build { get; init; }

    public required string DescriptorJson { get; set; }

    public required DateTimeOffset CreatedAtUtc { get; set; }
}
