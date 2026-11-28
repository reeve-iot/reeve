using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAbstractions;

/// <summary>Where a plugin reports its devices. A completed call means the host accepted the report, not that it is stored:
/// a state change completes once buffered, and under ingest pressure the host keeps a source's latest state and may drop
/// earlier ones. Report only the device records <c>Reeve.Contracts</c> and the SDK define, never a subclass of your own.</summary>
public interface IDeviceEventSink
{
    Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken);

    Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken);

    /// <summary>Raw state path: the plugin publishes raw vendor JSON and the framework decodes it on
    /// read.</summary>
    Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken);

    /// <summary>Driver-model state path: a normalised canonical state plus the opaque vendor payload, which is
    /// never parsed above the source boundary. The host keeps the payload only when it is a JSON document and
    /// discards any other payload without dropping the canonical state. The default delegates to the raw state overload.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = HostOnlyDefault)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = HostOnlyDefault)]
    Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken) =>
        DeviceStateChangedAsync(
            deviceSourceId,
            rawVendorPayload ?? JsonSerializer.Serialize(state, state.GetType()),
            cancellationToken);

    /// <summary>Declares which canonical capabilities this source exposes. The descriptor is a SNAPSHOT: any
    /// change to the set or its domains must re-send the whole thing, since the framework replaces it wholesale.</summary>
    Task DeviceCapabilitiesChangedAsync(string deviceSourceId, CapabilityAvailabilityDescriptor descriptor, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Reports whether a source is reachable; repeats are deduplicated, so calling it every poll is safe.
    /// A state update already implies online, so reporting <c>false</c> alongside one makes the source alternate.</summary>
    Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken);

    /// <summary>Stateless momentary event: no state write, no descriptor, no telemetry.
    /// rawPayload/observedAtUtc are cluster-stable dedup keys, never sent to the frontend.</summary>
    Task DeviceEventOccurredAsync(string deviceSourceId, Reeve.Contracts.DeviceEventOccurredEvent @event, string? rawPayload = null, DateTimeOffset? observedAtUtc = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    private const string HostOnlyDefault =
        "Every sink outside the host overrides this overload, so the default runs only in the JIT-compiled host.";
}
