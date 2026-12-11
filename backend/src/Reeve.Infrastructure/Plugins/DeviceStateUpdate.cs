using CanonicalDevice = Reeve.Contracts.Devices.Canonical.CanonicalDevice;

namespace Reeve.Infrastructure.Plugins;

internal sealed record DeviceStateUpdate(
    string DeviceSourceId, string StateJson, DateTimeOffset CapturedAtUtc, CanonicalDevice? CanonicalState = null, DateTimeOffset? SourceObservedAtUtc = null, bool StateOnly = false);
