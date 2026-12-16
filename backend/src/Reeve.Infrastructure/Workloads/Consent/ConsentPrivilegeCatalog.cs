using System.Globalization;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain.Network;

namespace Reeve.Infrastructure.Workloads.Consent;

public sealed record ConsentPrivilegeCatalogEntry
{
    public required string CodeTemplate { get; init; }

    public required string LabelTemplate { get; init; }

    public required string Severity { get; init; }

    public bool IsDanger => string.Equals(Severity, ConsentSeverity.Danger, StringComparison.Ordinal);

    public ConsentPrivilegeItem Render() => Build(CodeTemplate, LabelTemplate);

    public ConsentPrivilegeItem RenderWith(string labelArgument)
        => Build(CodeTemplate, string.Format(CultureInfo.InvariantCulture, LabelTemplate, labelArgument));

    public ConsentPrivilegeItem RenderFor(string token) => Build(
        string.Format(CultureInfo.InvariantCulture, CodeTemplate, token),
        string.Format(CultureInfo.InvariantCulture, LabelTemplate, token));

    private ConsentPrivilegeItem Build(string code, string label) => new()
    {
        Code = code,
        Label = label,
        Severity = Severity,
    };
}

public static class ConsentPrivilegeCodes
{
    public const string Privileged = "privileged";
    public const string RunAsRoot = "runAsRoot";
    public const string HostNetwork = "hostNetwork";
    public const string HostDbus = "hostDbus";
    public const string TunDevice = "tunDevice";
    public const string CallsBackendRest = "callsBackendRest";
    public const string CapabilityTemplate = "capability.{0}";
    public const string Device = "device";
    public const string DeviceGroup = "deviceGroup";
    public const string DeviceResource = "deviceResource";
    public const string FsGroup = "fsGroup";
    public const string HostPath = "hostPath";
    public const string AppArmorProfile = "appArmorProfile";
    public const string NodeLocalState = "nodeLocalState";
    public const string Mdns = "mdns";
    public const string Ipv6Required = "ipv6Required";

    public const string NetworkModeOperatorNetwork = "networkMode.operatorNetwork";
    public const string NetworkUnfiltered = "network.unfiltered";
}

public static class ConsentPrivilegeCatalog
{
    public static readonly ConsentPrivilegeCatalogEntry Privileged = Danger(
        ConsentPrivilegeCodes.Privileged, "Runs as a fully privileged container (root on the node)");

    public static readonly ConsentPrivilegeCatalogEntry RunAsRoot = Danger(
        ConsentPrivilegeCodes.RunAsRoot, "Runs the container process as root (UID 0)");

    public static readonly ConsentPrivilegeCatalogEntry HostNetwork = Danger(
        ConsentPrivilegeCodes.HostNetwork, "Shares the host network stack (sees all host traffic and ports)");

    public static readonly ConsentPrivilegeCatalogEntry HostDbus = Danger(
        ConsentPrivilegeCodes.HostDbus, "Mounts the host D-Bus socket directory{0}");

    public static readonly ConsentPrivilegeCatalogEntry TunDevice = Danger(
        ConsentPrivilegeCodes.TunDevice, "Accesses the host /dev/net/tun device (creates VPN/tunnel interfaces)");

    public static readonly ConsentPrivilegeCatalogEntry CallsBackendRest = Danger(
        ConsentPrivilegeCodes.CallsBackendRest, "Calls the Reeve backend REST API as this plugin instance");

    public static readonly ConsentPrivilegeCatalogEntry Capability = Danger(
        ConsentPrivilegeCodes.CapabilityTemplate, "Grants the Linux capability {0}");

    private const string UserSwitchingConsequence =
        "Without a user namespace these are the node's own IDs, so toward the host paths, devices and sockets the "
        + "workload is given it can act as any user or group on the node.";

    private static readonly Dictionary<string, string> CapabilityConsequences =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SETUID"] = ": its root process can switch to any user ID. " + UserSwitchingConsequence,
            ["SETGID"] = ": its root process can switch to any group ID and supplementary groups. "
                + UserSwitchingConsequence,
        };

    public static readonly ConsentPrivilegeCatalogEntry Device = Danger(
        ConsentPrivilegeCodes.Device, "Accesses the host device {0}");

    public static readonly ConsentPrivilegeCatalogEntry DeviceResource = Danger(
        ConsentPrivilegeCodes.DeviceResource,
        "Is given one {0} from the cluster's device plugin, a device such as a GPU, without privileged mode");

    public static readonly ConsentPrivilegeCatalogEntry DeviceGroup = Danger(
        ConsentPrivilegeCodes.DeviceGroup,
        "Joins the owning group of its host device — that opens EVERY device on the node owned by that "
        + "group (e.g. every GPU in the 'render' group), not only the selected one");

    public static readonly ConsentPrivilegeCatalogEntry FsGroup = Danger(
        ConsentPrivilegeCodes.FsGroup,
        "Joins group {0}: every volume the workload declares is handed to that group and made writable for it "
        + "(on Kubernetes when the storage supports it; on Docker a short-lived helper runs the workload image "
        + "as root to do so, on every start). The group also opens anything it owns among the host paths, "
        + "devices and D-Bus sockets this workload mounts.");

    public static readonly ConsentPrivilegeCatalogEntry HostPath = Danger(
        ConsentPrivilegeCodes.HostPath,
        "Mounts the host path {0} read-only: it can read everything under it, and can connect to any socket "
        + "there (a container runtime or D-Bus socket accepts commands through a read-only mount)");

    public static readonly ConsentPrivilegeCatalogEntry AppArmorProfile = Danger(
        ConsentPrivilegeCodes.AppArmorProfile,
        "Runs under the host's AppArmor profile {0} instead of the container runtime's default: that profile, "
        + "which the operator loads on the host, decides what the workload may reach there");

    public static readonly ConsentPrivilegeCatalogEntry NodeLocalState = Danger(
        ConsentPrivilegeCodes.NodeLocalState, "Writes persistent state to the node's filesystem ({0})");

    public static readonly ConsentPrivilegeCatalogEntry Mdns = Info(
        ConsentPrivilegeCodes.Mdns, "Uses mDNS/multicast on the local network for device discovery");

    public static readonly ConsentPrivilegeCatalogEntry Ipv6Required = Info(
        ConsentPrivilegeCodes.Ipv6Required, "Requires IPv6 on the pod network");

    public static readonly ConsentPrivilegeCatalogEntry NetworkModeOperatorNetwork = Danger(
        ConsentPrivilegeCodes.NetworkModeOperatorNetwork,
        "Runs on the operator-supplied network(s){0}. The workload is reachable on, and can reach, "
        + "that network segment directly.");

    public static readonly ConsentPrivilegeCatalogEntry NetworkUnfiltered = Danger(
        ConsentPrivilegeCodes.NetworkUnfiltered,
        "Traffic on this network is not seen by the platform's filtering (Kubernetes NetworkPolicy "
        + "and kube-proxy; the Docker daemon's bridge firewall).");

    public static IReadOnlyDictionary<string, ConsentPrivilegeCatalogEntry> ByCodeTemplate { get; } =
        new[]
        {
            Privileged, RunAsRoot, HostNetwork, HostDbus, TunDevice, CallsBackendRest, Capability,
            Device, DeviceResource, DeviceGroup, FsGroup, HostPath, AppArmorProfile, NodeLocalState, Mdns, Ipv6Required,
            NetworkModeOperatorNetwork, NetworkUnfiltered,
        }.ToDictionary(e => e.CodeTemplate, e => e, StringComparer.Ordinal);

    public static IReadOnlyList<ConsentPrivilegeItem> Project(
        WorkloadPrivilegeRequirements profile,
        IReadOnlyDictionary<string, string?> resolvedParameters)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(resolvedParameters);

        var items = new List<ConsentPrivilegeItem>();

        AppendPlatformItems(items, profile);

        AppendHardwareItems(items, profile);

        AppendNetworkItems(items, profile, resolvedParameters);

        if (profile.Mdns)
            items.Add(Mdns.Render());
        if (profile.Ipv6Required)
            items.Add(Ipv6Required.Render());

        return items;
    }

    private static void AppendPlatformItems(List<ConsentPrivilegeItem> items, WorkloadPrivilegeRequirements profile)
    {
        if (profile.Privileged)
            items.Add(Privileged.Render());
        if (profile.RunAsRoot)
            items.Add(RunAsRoot.Render());
        if (profile.HostNetwork)
            items.Add(HostNetwork.Render());
        if (profile.HostDbus)
        {
            var path = profile.DbusPaths.OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault();
            items.Add(HostDbus.RenderWith(string.IsNullOrEmpty(path) ? string.Empty : $" ({path})"));
        }
        if (profile.TunDevice)
            items.Add(TunDevice.Render());
        if (profile.CallsBackendRest)
            items.Add(CallsBackendRest.Render());
    }

    private static void AppendHardwareItems(List<ConsentPrivilegeItem> items, WorkloadPrivilegeRequirements profile)
    {
        foreach (var cap in profile.Capabilities.OrderBy(c => c, StringComparer.Ordinal))
            items.Add(RenderCapability(cap));

        foreach (var path in profile.DevicePaths.OrderBy(p => p, StringComparer.Ordinal))
            items.Add(Device.RenderWith(path));

        foreach (var resource in profile.DeviceResources.OrderBy(r => r, StringComparer.Ordinal))
            items.Add(DeviceResource.RenderWith(resource));

        if (profile.JoinsDeviceGroups)
            items.Add(DeviceGroup.Render());

        if (profile.FsGroup is { } fsGroup)
            items.Add(FsGroup.RenderWith(fsGroup.ToString(CultureInfo.InvariantCulture)));

        foreach (var path in profile.HostPaths.OrderBy(p => p, StringComparer.Ordinal))
            items.Add(HostPath.RenderWith(path));

        if (profile.AppArmorProfile is { Length: > 0 } appArmorProfile)
            items.Add(AppArmorProfile.RenderWith(appArmorProfile));

        if (profile.NodeLocalState is { } nls)
            items.Add(NodeLocalState.RenderWith(CriticalityToken(nls.Criticality)));
    }

    public static IReadOnlyList<string> DangerLabels(IReadOnlyList<ConsentPrivilegeItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items
            .Where(i => string.Equals(i.Severity, ConsentSeverity.Danger, StringComparison.Ordinal))
            .Select(i => i.Label)
            .ToList();
    }

    private static void AppendNetworkItems(
        List<ConsentPrivilegeItem> items,
        WorkloadPrivilegeRequirements profile,
        IReadOnlyDictionary<string, string?> resolvedParameters)
    {
        if (profile.NetworkMode != WorkloadNetworkMode.OperatorNetwork)
            return;

        resolvedParameters.TryGetValue(
            WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter, out var attachmentsValue);
        var names = WorkloadNetworkAttachmentGrammar.SplitNames(attachmentsValue);

        items.Add(NetworkModeOperatorNetwork.RenderWith(
            names.Count == 0 ? string.Empty : ": " + string.Join(", ", names)));
        items.Add(NetworkUnfiltered.Render());
    }

    private static ConsentPrivilegeItem RenderCapability(string capability)
    {
        var item = Capability.RenderFor(capability);
        return CapabilityConsequences.TryGetValue(capability, out var consequence)
            ? item with { Label = item.Label + consequence }
            : item;
    }

    private static string CriticalityToken(VolumeCriticality criticality) => criticality switch
    {
        VolumeCriticality.Cache => "cache",
        VolumeCriticality.Recoverable => "recoverable",
        VolumeCriticality.Critical => "critical",
        _ => criticality.ToString().ToLowerInvariant(),
    };

    private static ConsentPrivilegeCatalogEntry Danger(string codeTemplate, string labelTemplate) => new()
    {
        CodeTemplate = codeTemplate,
        LabelTemplate = labelTemplate,
        Severity = ConsentSeverity.Danger,
    };

    private static ConsentPrivilegeCatalogEntry Info(string codeTemplate, string labelTemplate) => new()
    {
        CodeTemplate = codeTemplate,
        LabelTemplate = labelTemplate,
        Severity = ConsentSeverity.Info,
    };
}
