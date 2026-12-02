namespace Reeve.Domain.Entities;

public sealed class PluginTypeDescriptorRecord
{
    public required string PluginTypeId { get; init; }

    public required string AssemblySha256 { get; init; }

    public required int SchemaNumber { get; init; }

    public required string DescriptorJson { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }
}
