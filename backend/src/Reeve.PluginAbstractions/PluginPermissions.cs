using System.Linq;
namespace Reeve.PluginAbstractions;

/// <summary>The closed set of plugin permission codes; enforcement reads the GRANTED set only. Matched
/// case-sensitively and exactly — an unknown code is rejected at parse, never canonicalized. Distinct from RBAC.</summary>
public static class PluginPermissions
{
    public const string DevicesRead    = "devices.read";
    public const string DevicesControl = "devices.control";
    public const string ScenesControl  = "scenes.control";
    public const string Settings       = "settings";
    public const string OAuthClient    = "oauth.client";
    public const string HttpOutbound   = "http.outbound";

    /// <summary>Grants <see cref="IMqttEgress"/>: a session to the broker the request names, which must be on the
    /// granted host allowlist (typically a <c>config:{field}:host</c> token for the field the owner types the broker
    /// into). A request that names no broker is refused; nothing is inherited from the host.</summary>
    public const string MqttOutbound   = "mqtt.outbound";

    public const string Cache          = "cache";
    public const string Storage        = "storage";
    public const string PluginsInvoke  = "plugins.invoke";
    public const string UsersPush      = "users.push";

    /// <summary>Grants <see cref="IDeviceEventContribution"/> — reporting an event onto a device this plugin
    /// does NOT own. The owner is never consulted, so a detector needs no cooperation from the camera's plugin.</summary>
    public const string DevicesEventsWrite = "devices.events.write";

    /// <summary>A KIND gate, not a facade: without it the <see cref="IHttpEndpointPlugin"/> route is not mounted.
    /// Unlike the other codes it maps to no sub-facade — it controls the loader/route bridge, not the granted bag.</summary>
    public const string HttpEndpoints  = "http.endpoints";

    /// <summary>Requested by any plugin declaring a <c>deployment</c> section. Distinct from the human/RBAC
    /// <c>workloads.approve</c> code, which governs which USER may approve privileged deployment installs.</summary>
    public const string WorkloadsDeploy = "workloads.deploy";

    /// <summary>Grants the <see cref="IWorkloadCommandSender"/> sub-facade — outbound commands to the plugin's own
    /// sidecars. The facade binds to the CALLING plugin's instance id: the security boundary against commanding another plugin's workloads.</summary>
    public const string WorkloadsCommand = "workloads.command";

    /// <summary>All valid codes, in declaration order — the single source of truth for parse-validation,
    /// the install consent UI, and the reflection-driven theory. Wrap in an Ordinal HashSet for membership.</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        DevicesRead, DevicesControl, ScenesControl, Settings, OAuthClient,
        HttpOutbound, MqttOutbound, Cache, Storage, PluginsInvoke, UsersPush, HttpEndpoints,
        WorkloadsDeploy, WorkloadsCommand, DevicesEventsWrite,
    };

    /// <summary>The codes the <c>hosts</c> axis serves: every code that opens a socket AS the plugin, on a
    /// transport where the operator picks the peer. Declaring one REQUIRES hosts, and hosts requires one.</summary>
    public static readonly IReadOnlyList<string> HostScopedCodes = new[] { HttpOutbound, MqttOutbound };

    /// <summary>The codes the <c>deviceTypes</c> axis serves — every code whose reach over ANOTHER plugin's
    /// devices that scope narrows. A list, not a pair, so a fourth such code cannot be forgotten here.</summary>
    public static readonly IReadOnlyList<string> DeviceScopedCodes = new[] { DevicesRead, DevicesControl, DevicesEventsWrite };

    /// <summary>True when the code set declares anything the <c>deviceTypes</c> axis applies to.</summary>
    public static bool DeclaresDeviceScopedCode(IEnumerable<string> codes)
        => codes is not null && codes.Any(code => DeviceScopedSet.Contains(code));

    /// <summary>True when the code set declares anything the <c>hosts</c> axis applies to.</summary>
    public static bool DeclaresHostScopedCode(IEnumerable<string> codes)
        => codes is not null && codes.Any(code => HostScopedSet.Contains(code));

    /// <summary>Case-sensitive (Ordinal) membership test used by ParseManifest and the factory clamp.</summary>
    public static bool IsKnown(string code) => KnownSet.Contains(code);

    private static readonly HashSet<string> KnownSet = new(All, StringComparer.Ordinal);

    private static readonly HashSet<string> HostScopedSet = new(HostScopedCodes, StringComparer.Ordinal);

    private static readonly HashSet<string> DeviceScopedSet = new(DeviceScopedCodes, StringComparer.Ordinal);
}
