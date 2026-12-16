using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DenyAllHostServices : IPluginHostServices
{
    public static readonly DenyAllHostServices Instance = new();

    private DenyAllHostServices()
    {
    }

    private static InvalidOperationException Unavailable(string capability) => new(
        $"Capability '{capability}' is unavailable: this call has no grant-scoped plugin instance.");

    public IPluginAuditSink AuditSink => throw Unavailable(nameof(AuditSink));
    public IDeviceEventSink DeviceEvents => throw Unavailable(nameof(DeviceEvents));
    public IMemoryCache Cache => throw Unavailable(nameof(Cache));
    public ILogger Logger => NullLogger.Instance;
    public IPluginIssueRegistry IssueRegistry => throw Unavailable(nameof(IssueRegistry));
    public IPluginDataProtector DataProtector => throw Unavailable(nameof(DataProtector));
    public string ReplicaId => "deny-all";
    public IReadOnlyCollection<string> GrantedPermissions => Array.Empty<string>();
    public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.NoTypes;

    public T? TryGet<T>() where T : class => null;
}
