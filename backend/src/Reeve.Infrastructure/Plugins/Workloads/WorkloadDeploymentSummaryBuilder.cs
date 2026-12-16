using System.Text.Json;
using Reeve.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;

namespace Reeve.Infrastructure.Plugins.Workloads;

public static class DeploymentPrivilegeTokens
{
    public const string HostNetwork = "hostNetwork";
    public const string Mdns = "mdns";
    public const string Ipv6Required = "ipv6Required";
    public const string NetworkAttachment = "networkAttachment";
    public const string Privileged = "privileged";
    public const string RunAsRoot = "runAsRoot";
    public const string HostDbus = "hostDbus";
    public const string TunDevice = "tunDevice";
    public const string CallsBackendRest = "callsBackendRest";
    public const string NodeLocalState = "nodeLocalState";
    public const string DevicePath = "devicePath";
    public const string DeviceGroup = "deviceGroup";
    public const string DeviceResource = "deviceResource";
    public const string FsGroup = "fsGroup";
    public const string HostPath = "hostPath";

    public const string CapabilityPrefix = "capability:";
}

public static class WorkloadDeploymentSummaryBuilder
{
    public static WorkloadDeploymentSummary? Build(DeploymentManifest? deployment)
    {
        if (deployment is null || deployment.Workloads is not { Count: > 0 } workloads)
            return null;

        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        var privileges = new SortedSet<string>(StringComparer.Ordinal);
        var hasUnsupportedPodPatch = false;

        foreach (var w in workloads)
        {
            kinds.Add(KindToWire(w.Kind));

            if (w.Network is { } net)
                AddNetworkPrivileges(net, privileges);

            if (w.Privileges is { } priv)
                AddPrivilegeTokens(priv, privileges);

            if (w.UnsupportedPodPatch is { } patch && HasPatchOps(patch))
                hasUnsupportedPodPatch = true;
        }

        return new WorkloadDeploymentSummary(
            HasDeployment: true,
            WorkloadKinds: kinds.ToList(),
            Privileges: privileges.ToList(),
            HasUnsupportedPodPatch: hasUnsupportedPodPatch,
            CrossRegistry: null);
    }

    private static void AddNetworkPrivileges(WorkloadNetwork net, SortedSet<string> privileges)
    {
        if (net.HostNetwork) privileges.Add(DeploymentPrivilegeTokens.HostNetwork);
        if (net.Mdns) privileges.Add(DeploymentPrivilegeTokens.Mdns);
        if (net.Ipv6Required) privileges.Add(DeploymentPrivilegeTokens.Ipv6Required);
        if (net.Attachments.Count > 0) privileges.Add(DeploymentPrivilegeTokens.NetworkAttachment);
    }

    private static void AddPrivilegeTokens(WorkloadPrivileges priv, SortedSet<string> privileges)
    {
        if (priv.Privileged) privileges.Add(DeploymentPrivilegeTokens.Privileged);
        if (priv.RunAsRoot) privileges.Add(DeploymentPrivilegeTokens.RunAsRoot);
        if (priv.HostDbus) privileges.Add(DeploymentPrivilegeTokens.HostDbus);
        if (priv.TunDevice) privileges.Add(DeploymentPrivilegeTokens.TunDevice);
        if (priv.CallsBackendRest) privileges.Add(DeploymentPrivilegeTokens.CallsBackendRest);
        if (priv.NodeLocalState is not null) privileges.Add(DeploymentPrivilegeTokens.NodeLocalState);
        if (priv.FsGroup is not null) privileges.Add(DeploymentPrivilegeTokens.FsGroup);

        foreach (var cap in priv.Capabilities)
            privileges.Add(DeploymentPrivilegeTokens.CapabilityPrefix + CapabilityToWire(cap));

        if (priv.Devices.Count > 0)
            privileges.Add(DeploymentPrivilegeTokens.DevicePath);

        if (priv.Devices.Any(d => d.Group != WorkloadDeviceGroup.None))
            privileges.Add(DeploymentPrivilegeTokens.DeviceGroup);

        if (priv.DeviceResources.Count > 0)
            privileges.Add(DeploymentPrivilegeTokens.DeviceResource);

        if (priv.HostPaths.Count > 0)
            privileges.Add(DeploymentPrivilegeTokens.HostPath);
    }

    private static string KindToWire(WorkloadKind kind) => kind switch
    {
        WorkloadKind.Service => "service",
        WorkloadKind.SingleNode => "single-node",
        WorkloadKind.PerNode => "per-node",
        WorkloadKind.ScanPerNode => "scan-per-node",
        _ => kind.ToString(),
    };

    private static string CapabilityToWire(WorkloadCapability cap) => cap switch
    {
        WorkloadCapability.NetAdmin => "NET_ADMIN",
        WorkloadCapability.NetRaw => "NET_RAW",
        WorkloadCapability.SysAdmin => "SYS_ADMIN",
        WorkloadCapability.NetBindService => "NET_BIND_SERVICE",
        WorkloadCapability.SetUid => "SETUID",
        WorkloadCapability.SetGid => "SETGID",
        _ => cap.ToString(),
    };

    private static bool HasPatchOps(UnsupportedPodPatch patch)
        => patch.Body.ValueKind == JsonValueKind.Array && patch.Body.GetArrayLength() > 0;
}
