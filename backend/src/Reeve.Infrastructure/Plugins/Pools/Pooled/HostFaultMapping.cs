using System.Globalization;
using System.Security.Cryptography;
using Reeve.Application.Devices;
using Reeve.Application.Scenes;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class HostFaultMapping
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public static PoolCallException ToCallException(Exception exception) =>
        exception switch
        {
            PoolCallException call => call,
            PluginPermissionDeniedException denied => new PoolCallException(
                HostFaultCodes.PermissionDenied,
                denied.Message,
                new Dictionary<string, string> { [HostFaultData.Permission] = denied.Code }),
            PeerPluginNotAvailableException notAvailable => new PoolCallException(
                HostFaultCodes.PeerNotAvailable,
                notAvailable.Message,
                NotAvailableData(notAvailable)),
            PeerPluginAmbiguousException ambiguous => new PoolCallException(
                HostFaultCodes.PeerAmbiguous,
                ambiguous.Message,
                new Dictionary<string, string>
                {
                    [HostFaultData.PluginTypeId] = ambiguous.PluginTypeId,
                    [HostFaultData.MatchCount] = ambiguous.MatchCount.ToString(CultureInfo.InvariantCulture),
                }),
            OperationCanceledException => new PoolCallException(HostFaultCodes.HostCancelled, exception.Message, NoData),
            PeerInvokeException => new PoolCallException(HostFaultCodes.PeerFailed, exception.Message, NoData),
            CryptographicException => new PoolCallException(HostFaultCodes.CryptographyFailed, exception.Message, NoData),
            DeviceNotFoundException
                or DeviceAccessDeniedException
                or SceneNotFoundException
                or SceneAccessDeniedException
                or WorkflowNotFoundException
                or HelperNotFoundDomainException
                or HelperNotACounterDomainException
                or TypedCommandsNotSupportedException
                or DeviceOfflineCommandException => new PoolCallException(HostFaultCodes.InvalidOperation, exception.Message, NoData),
            InvalidDeviceCommandException or HelperInvalidValueDomainException => new PoolCallException(HostFaultCodes.ArgumentInvalid, exception.Message, NoData),
            ArgumentException => new PoolCallException(HostFaultCodes.ArgumentInvalid, exception.Message, NoData),
            _ when exception.GetType() == typeof(NotSupportedException) => new PoolCallException(HostFaultCodes.NotSupported, exception.Message, NoData),
            _ when exception.GetType() == typeof(InvalidOperationException) => new PoolCallException(HostFaultCodes.InvalidOperation, exception.Message, NoData),
            _ => new PoolCallException(HostFaultCodes.HostFailed, $"{exception.GetType().Name}: {exception.Message}", NoData),
        };

    private static Dictionary<string, string> NotAvailableData(PeerPluginNotAvailableException exception)
    {
        var data = new Dictionary<string, string> { [HostFaultData.PluginTypeId] = exception.PluginTypeId };
        var prefix = new PeerPluginNotAvailableException(exception.PluginTypeId).Message + " ";
        if (exception.Message.StartsWith(prefix, StringComparison.Ordinal))
        {
            data[HostFaultData.Detail] = exception.Message[prefix.Length..];
        }

        return data;
    }
}
