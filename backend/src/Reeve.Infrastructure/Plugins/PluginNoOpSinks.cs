using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins;

internal sealed class ConfigFlowNoOpDeviceEventSink : IDeviceEventSink
{
    public static readonly ConfigFlowNoOpDeviceEventSink Instance = new();

    private ConfigFlowNoOpDeviceEventSink() { }

    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

internal sealed class ConfigFlowNoOpPluginIssueRegistry : IPluginIssueRegistry
{
    public static readonly ConfigFlowNoOpPluginIssueRegistry Instance = new();

    private ConfigFlowNoOpPluginIssueRegistry() { }

    public Task RaiseIssueAsync(
        string code,
        IssueSeverity severity,
        string message,
        string? fixHint = null,
        string? repairFlowId = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RaiseIssueAsync(IssueReport report, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class ConfigFlowNoOpPluginDeviceMetadata : IPluginDeviceMetadata
{
    public static readonly ConfigFlowNoOpPluginDeviceMetadata Instance = new();

    private ConfigFlowNoOpPluginDeviceMetadata() { }

    public Task<System.Text.Json.JsonDocument?> GetAsync(Guid logicalDeviceId, CancellationToken ct) =>
        Task.FromResult<System.Text.Json.JsonDocument?>(null);

    public Task SetAsync(Guid logicalDeviceId, System.Text.Json.JsonDocument? metadata, CancellationToken ct) =>
        Task.CompletedTask;

    public Task DeleteAsync(Guid logicalDeviceId, CancellationToken ct) =>
        Task.CompletedTask;

    public Task<IReadOnlyDictionary<Guid, System.Text.Json.JsonDocument?>> GetAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, System.Text.Json.JsonDocument?>>(
            new Dictionary<Guid, System.Text.Json.JsonDocument?>());
}
