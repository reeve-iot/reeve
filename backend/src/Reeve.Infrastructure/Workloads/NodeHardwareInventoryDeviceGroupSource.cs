using System.Globalization;
using System.Text.Json;
using Reeve.Application.Discovery;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;

using Reeve.Workloads.Domain.DesiredSpec;
namespace Reeve.Infrastructure.Workloads;

public sealed class NodeHardwareInventoryDeviceGroupSource : IWorkloadDeviceGroupSource
{
    private const string GroupIdAttribute = "gid";

    private readonly INodeHardwareInventoryStore inventory;

    public NodeHardwareInventoryDeviceGroupSource(INodeHardwareInventoryStore inventory)
        => this.inventory = inventory;

    public async Task<IReadOnlyList<int?>> FindDeviceGroupIdsAsync(
        string devicePath, CancellationToken cancellationToken)
    {
        var rows = await inventory.FindByDevicePathAsync(devicePath, cancellationToken).ConfigureAwait(false);

        var groupIds = new List<int?>(rows.Count);
        foreach (var row in rows)
        {
            groupIds.Add(ReadGroupId(row.AttributesJson));
        }

        return groupIds;
    }

    private static int? ReadGroupId(string? attributesJson)
    {
        if (string.IsNullOrWhiteSpace(attributesJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(attributesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty(GroupIdAttribute, out var element))
            {
                return null;
            }

            var groupId = element.ValueKind switch
            {
                JsonValueKind.Number when element.TryGetInt32(out var number) => number,
                JsonValueKind.String when int.TryParse(
                    element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => 0,
            };
            return groupId > 0 ? groupId : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
