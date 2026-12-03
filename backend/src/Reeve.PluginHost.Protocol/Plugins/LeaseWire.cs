using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class LeaseTargets
{
    public const string Acquire = "host.lease.acquire";
    public const string Check = "host.lease.check";
    public const string Release = "host.lease.release";
    public const string Lost = "plugin.lease.lost";
    public const string HolderCommand = "host.holder.command";
    public const string HolderRawCommand = "host.holder.raw-command";
    public const string HolderResync = "host.holder.resync";
}

public static class LeaseFaultCodes
{
    public const string LeaseLimit = "lease_limit";
    public const string HolderUnavailable = "holder_unavailable";
    public const string HolderUnconfirmed = "holder_unconfirmed";
    public const string HolderFailed = "holder_failed";
}

public static class LeaseFaultData
{
    public const string Reason = "reason";
    public const string ReasonCode = "reasonCode";
}

public static class LeaseWireLimits
{
    public const int MaxLeasesPerInstance = 256;
}

public sealed record LeaseAcquireRequest(Guid InstanceId, string ResourceId);

public sealed record LeaseAcquireResponse(string? LeaseId, int ValidForMs);

public sealed record LeaseCheckRequest(Guid InstanceId, IReadOnlyList<string> LeaseIds);

public sealed record LeaseValidity(string LeaseId, int ValidForMs);

public sealed record LeaseCheckResponse(IReadOnlyList<LeaseValidity> Held);

public sealed record LeaseReleaseRequest(Guid InstanceId, string LeaseId);

public sealed record LeaseLostNotice(Guid InstanceId, IReadOnlyList<string> LeaseIds);

public sealed record HolderTypedCommandRequest(Guid InstanceId, string ResourceId, string DeviceSourceId, DeviceCommand Command);

public sealed record HolderRawCommandRequest(Guid InstanceId, string ResourceId, string DeviceSourceId, string CommandName, string PayloadJson);

public sealed record HolderResyncRequest(Guid InstanceId, string ResourceId);
