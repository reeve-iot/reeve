using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.Network;

namespace Reeve.Infrastructure.Workloads.Consent;

public enum WorkloadConsentDecisionKind
{
    Allowed = 0,

    EscalationBlocked = 1,

    RevokePrivileged = 2,

    RevokeNonPrivileged = 3,

    AwaitConsent = 4,
}

public sealed record WorkloadConsentDecision
{
    private static readonly IReadOnlyList<string> NoViolations = Array.Empty<string>();

    public static readonly WorkloadConsentDecision Allowed = new(WorkloadConsentDecisionKind.Allowed, NoViolations);

    public static readonly WorkloadConsentDecision RevokePrivileged =
        new(WorkloadConsentDecisionKind.RevokePrivileged, NoViolations);

    public static readonly WorkloadConsentDecision RevokeNonPrivileged =
        new(WorkloadConsentDecisionKind.RevokeNonPrivileged, NoViolations);

    public static readonly WorkloadConsentDecision AwaitConsent =
        new(WorkloadConsentDecisionKind.AwaitConsent, NoViolations);

    private WorkloadConsentDecision(WorkloadConsentDecisionKind kind, IReadOnlyList<string> violations)
    {
        Kind = kind;
        Violations = violations;
    }

    public WorkloadConsentDecisionKind Kind { get; }

    public IReadOnlyList<string> Violations { get; }

    public static WorkloadConsentDecision EscalationBlocked(IReadOnlyList<string> violations)
    {
        ArgumentNullException.ThrowIfNull(violations);
        return new WorkloadConsentDecision(WorkloadConsentDecisionKind.EscalationBlocked, violations);
    }
}

public static class WorkloadConsentGate
{
    public static WorkloadConsentDecision Evaluate(
        WorkloadPrivilegeRequirements desired,
        WorkloadPrivilegeRequirements? consentedForWorkload,
        bool neverDeployed,
        bool desiredIsPrivileged)
    {
        ArgumentNullException.ThrowIfNull(desired);

        if (consentedForWorkload is null)
        {
            if (neverDeployed)
            {
                return WorkloadConsentDecision.AwaitConsent;
            }

            return desiredIsPrivileged
                ? WorkloadConsentDecision.RevokePrivileged
                : WorkloadConsentDecision.RevokeNonPrivileged;
        }

        return consentedForWorkload.Covers(desired, out var violations)
            ? WorkloadConsentDecision.Allowed
            : WorkloadConsentDecision.EscalationBlocked(violations);
    }

    public static bool IsPrivileged(WorkloadPrivilegeRequirements desired)
    {
        ArgumentNullException.ThrowIfNull(desired);
        return desired.Privileged
            || desired.RunAsRoot
            || desired.HostDbus
            || desired.TunDevice
            || desired.Capabilities.Count > 0
            || desired.DevicePaths.Count > 0
            || desired.DeviceResources.Count > 0
            || desired.DbusPaths.Count > 0
            || desired.HostPaths.Count > 0
            || desired.NodeLocalState is not null
            || desired.FsGroup is not null
            || desired.AppArmorProfile is not null;
    }

    public static bool IsPrivileged(WorkloadManifest workload)
    {
        ArgumentNullException.ThrowIfNull(workload);
        var privileges = workload.Privileges;
        if (privileges is null)
        {
            return false;
        }

        return privileges.Privileged
            || privileges.RunAsRoot
            || privileges.HostDbus
            || privileges.TunDevice
            || privileges.Capabilities.Count > 0
            || privileges.Devices.Count > 0
            || privileges.DeviceResources.Count > 0
            || privileges.HostPaths.Count > 0
            || privileges.NodeLocalState is not null
            || privileges.FsGroup is not null;
    }

    public static bool RequiresApproval(WorkloadManifest workload)
    {
        ArgumentNullException.ThrowIfNull(workload);
        return IsPrivileged(workload)
            || (workload.Network?.HostNetwork ?? false)
            || (workload.Network?.Attachments.Count ?? 0) > 0
            || workload.UnsupportedPodPatch is not null;
    }

    public static bool RequiresApproval(
        WorkloadManifest workload,
        IReadOnlyDictionary<string, string?>? resolvedParameters)
    {
        ArgumentNullException.ThrowIfNull(workload);

        if (RequiresApproval(workload))
        {
            return true;
        }

        if (resolvedParameters is null)
        {
            return false;
        }

        return resolvedParameters.TryGetValue(WorkloadNetworkAttachmentGrammar.NetworkModeParameter, out var mode)
            && string.Equals(mode?.Trim(), WorkloadNetworkAttachmentGrammar.OperatorNetworkMode, StringComparison.Ordinal);
    }
}
