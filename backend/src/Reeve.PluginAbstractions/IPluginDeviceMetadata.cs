using System.Text.Json;

namespace Reeve.PluginAbstractions;

/// <summary>Per-device metadata. A plugin reads the devices it may see: its own and those of its granted device types;
/// a read of any other device returns nothing. Only the plugin instance that owns a device writes or clears its
/// metadata: a write or clear on any other device, a granted-type one included, throws
/// <see cref="PluginPermissionDeniedException"/>.</summary>
public interface IPluginDeviceMetadata
{
    Task<JsonDocument?> GetAsync(Guid logicalDeviceId, CancellationToken ct);

    /// <summary>Replaces this device's plugin keys with <paramref name="metadata"/> (null clears them); the owner's
    /// keys (<c>isExposed</c> and <c>matterBridge*</c>) are kept and cannot be written by a plugin. A non-object
    /// document is stored and read back whole. Only the plugin instance that owns the device can write: a call from a
    /// trigger or a workflow block, which runs without one, owns no device and is refused like any other non-owner,
    /// and nothing is stored.</summary>
    /// <exception cref="PluginPermissionDeniedException">The device is not owned by this plugin instance.</exception>
    Task SetAsync(Guid logicalDeviceId, JsonDocument? metadata, CancellationToken ct);

    /// <summary>Removes the plugin keys; host keys (<c>matterBridge*</c>) and <c>isExposed</c> stay, because they
    /// belong to the owner and not to the plugin. Refused like <see cref="SetAsync"/> for a device this instance does not own
    /// and for a lane without a plugin instance.</summary>
    Task DeleteAsync(Guid logicalDeviceId, CancellationToken ct);

    Task<IReadOnlyDictionary<Guid, JsonDocument?>> GetAllAsync(CancellationToken ct);
}
