using System.Globalization;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class HostFacades
{
    public const string DevicesRead = "devices.read";
    public const string DevicesControl = "devices.control";
    public const string DeviceEvents = "devices.events";
    public const string Scenes = "scenes";
    public const string Settings = "settings";
    public const string OAuthTokens = "oauth.tokens";
    public const string Cache = "cache";
    public const string PushDevices = "push.devices";
    public const string WorkloadCommands = "workloads.commands";
    public const string WorkloadObservation = "workloads.observation";
    public const string WorkloadEndpoints = "workloads.endpoints";
    public const string Peers = "peers";
    public const string HttpEgress = "http.egress";
    public const string TlsTrust = "tls.trust";
    public const string Storage = "storage";
    public const string ConnectionOwnership = "connection.ownership";
}

public static class HostFaultCodes
{
    public const string PermissionDenied = "permission_denied";
    public const string PeerNotAvailable = "peer_not_available";
    public const string PeerAmbiguous = "peer_ambiguous";
    public const string PeerFailed = "peer_failed";
    public const string ArgumentInvalid = "argument_invalid";
    public const string InvalidOperation = "invalid_operation";
    public const string NotSupported = "not_supported";
    public const string FacadeNotGranted = "facade_not_granted";
    public const string HostFailed = "host_failed";
    public const string HostCancelled = "host_cancelled";
    public const string CryptographyFailed = "cryptography_failed";
    public const string LimitReached = "limit_reached";
}

public static class HostFaultData
{
    public const string Permission = "permission";
    public const string PluginTypeId = "pluginTypeId";
    public const string Detail = "detail";
    public const string MatchCount = "matchCount";
    public const string Resource = "resource";
    public const string Limit = "limit";
}

public static class HostLimitResources
{
    public const string Handles = "handles";
    public const string Uploads = "uploads";
    public const string Subscriptions = "subscriptions";
    public const string Leases = "leases";
    public const string ReplicaUploads = "replica-uploads";
}

public static class HostLimitRefusal
{
    public static PoolCallException Reached(string resource, int limit)
    {
        var number = limit.ToString(CultureInfo.InvariantCulture);
        var message = resource == HostLimitResources.ReplicaUploads
            ? $"The pool replica reached its limit of {number} uploads ({resource})."
            : $"The instance reached its limit of {number} {resource}.";
        return new PoolCallException(
            HostFaultCodes.LimitReached,
            message,
            new Dictionary<string, string>
            {
                [HostFaultData.Resource] = resource,
                [HostFaultData.Limit] = number,
            });
    }
}
