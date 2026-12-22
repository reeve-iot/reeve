using System.Collections.Frozen;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;

public sealed class MatterBridgeState
{
    internal MatterBridgeState(
        MatterBridgeOptions options,
        FrozenDictionary<Guid, MatterDeviceExposure> exposedDevices,
        FrozenDictionary<Guid, MatterSceneExposure> exportedScenes)
    {
        Options = options;
        ExposedDevices = exposedDevices;
        ExportedScenes = exportedScenes;
    }

    internal MatterBridgeOptions Options { get; }

    internal FrozenDictionary<Guid, MatterDeviceExposure> ExposedDevices { get; }

    internal FrozenDictionary<Guid, MatterSceneExposure> ExportedScenes { get; }

    internal static MatterBridgeState Build(MatterBridgeRows rows) => new(
        rows.Options ?? new MatterBridgeOptions(),
        rows.Devices.ToFrozenDictionary(row => row.LogicalDeviceId, row => row.Exposure),
        rows.Scenes.ToFrozenDictionary(row => row.Id, row => new MatterSceneExposure(row.Name, row.IsEnabled)));
}

internal sealed record MatterDeviceExposure(string? ExportedName, string? OnOffKind, string? AppliedAutoOnOffKind);

internal sealed record MatterSceneExposure(string Name, bool IsEnabled);

internal sealed record MatterBridgeRows(
    MatterBridgeOptions? Options, IReadOnlyList<MatterDeviceRow> Devices, IReadOnlyList<MatterSceneRow> Scenes)
{
    public IReadOnlyList<MatterAreaLabelRow> AreaLabels { get; init; } = [];

    public IReadOnlyList<MatterDescriptorRow> Descriptors { get; init; } = [];
}

internal sealed record MatterDeviceRow(Guid LogicalDeviceId, MatterDeviceExposure Exposure);

internal sealed record MatterAreaLabelRow(Guid LogicalDeviceId, string AreaId, string Label);

internal sealed record MatterDescriptorRow(Guid SourceId, string? DescriptorHash);

internal sealed record MatterSceneRow(Guid Id, string Name, bool IsEnabled);
