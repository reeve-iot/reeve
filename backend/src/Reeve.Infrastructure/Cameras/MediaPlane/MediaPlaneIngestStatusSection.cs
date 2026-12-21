using System.Text.Json;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneIngestStatusSection(IMediaPlaneSettings mediaPlane) : IStatusSectionSource
{
    public const string SectionName = "media-plane";

    private const string IngestAddressKey = "ingestAddress";

    public string Name => SectionName;

    public ValueTask<StatusSection> CollectAsync(CancellationToken cancellationToken)
    {
        var current = mediaPlane.Current;
        var values = current.ServesIngest
            ? new Dictionary<string, object?> { [IngestAddressKey] = current.IngestAddress!.AbsoluteUri }
            : new Dictionary<string, object?>();
        return ValueTask.FromResult(new StatusSection { Name = SectionName, Values = values });
    }

    public static Uri? IngestAddressOf(ClusterMemberStatus member) =>
        member.Sections.FirstOrDefault(section => string.Equals(section.Name, SectionName, StringComparison.Ordinal)) is { } section
        && section.Values.ValueKind == JsonValueKind.Object
        && section.Values.TryGetProperty(IngestAddressKey, out var address)
        && address.ValueKind == JsonValueKind.String
        && Uri.TryCreate(address.GetString(), UriKind.Absolute, out var ingest)
            ? ingest
            : null;
}
