using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class OnboardingTargets
{
    public const string Context = "plugin.onboarding.context";
    public const string Complete = "plugin.onboarding.complete";
}

[JsonConverter(typeof(StrictStringEnumConverter<CommissionStatusWire>))]
public enum CommissionStatusWire
{
    Commissioned,
    Failed,
    NodeJoinedInterviewIncomplete,
}

public sealed record ThreadDatasetWire(string OperationalDatasetTlv, string? BorderAgentId)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("OperationalDatasetTlv = ").Append(OperationalDatasetTlv.Length.ToString(CultureInfo.InvariantCulture)).Append(" characters")
            .Append(", BorderAgentId = ").Append(BorderAgentId);
        return true;
    }
}

public sealed record OnboardingContextWire(ThreadDatasetWire? Thread);

public sealed record NetworkLocationWire(string IpAddress, int Port);

public sealed record DeviceDescriptorWire(int VendorId, int ProductId, int DeviceType);

public sealed record OnboardingResultWire(NetworkLocationWire NetworkLocation, string Passcode, DeviceDescriptorWire DeviceDescriptor)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("NetworkLocation = ").Append(NetworkLocation)
            .Append(", Passcode = ").Append(Passcode.Length.ToString(CultureInfo.InvariantCulture)).Append(" characters")
            .Append(", DeviceDescriptor = ").Append(DeviceDescriptor);
        return true;
    }
}

public sealed record OnboardingCompleteRequest(Guid InstanceId, OnboardingResultWire Result, OnboardingContextWire Context);

public sealed record CommissionResultWire(string NodeId, string FabricId, CommissionStatusWire Status);

public static class OnboardingWireMapping
{
    public static OnboardingContextWire ToWire(OnboardingContext context) =>
        new(context.Thread is { } thread ? new ThreadDatasetWire(thread.OperationalDatasetTlv, thread.BorderAgentId) : null);

    public static OnboardingContext ToSdk(OnboardingContextWire context) =>
        new() { Thread = context.Thread is { } thread ? new ThreadOperationalDataset(thread.OperationalDatasetTlv, thread.BorderAgentId) : null };

    public static OnboardingResultWire ToWire(OnboardingResult result) =>
        new(
            new NetworkLocationWire(result.NetworkLocation.IpAddress, result.NetworkLocation.Port),
            result.Passcode,
            new DeviceDescriptorWire(result.DeviceDescriptor.VendorId, result.DeviceDescriptor.ProductId, result.DeviceDescriptor.DeviceType));

    public static OnboardingResult ToSdk(OnboardingResultWire result) =>
        new(
            new NetworkLocation(result.NetworkLocation.IpAddress, result.NetworkLocation.Port),
            result.Passcode,
            new DeviceDescriptor(result.DeviceDescriptor.VendorId, result.DeviceDescriptor.ProductId, result.DeviceDescriptor.DeviceType));

    public static CommissionResultWire ToWire(CommissionResult result) =>
        new(result.NodeId, result.FabricId, ToWire(result.Status));

    public static CommissionResult ToSdk(CommissionResultWire result) =>
        new(result.NodeId, result.FabricId, ToSdk(result.Status));

    public static CommissionStatusWire ToWire(CommissionStatus status) => status switch
    {
        CommissionStatus.Commissioned => CommissionStatusWire.Commissioned,
        CommissionStatus.Failed => CommissionStatusWire.Failed,
        CommissionStatus.NodeJoinedInterviewIncomplete => CommissionStatusWire.NodeJoinedInterviewIncomplete,
        _ => throw new InvalidOperationException("The commission status is not one the protocol carries."),
    };

    public static CommissionStatus ToSdk(CommissionStatusWire status) => status switch
    {
        CommissionStatusWire.Commissioned => CommissionStatus.Commissioned,
        CommissionStatusWire.Failed => CommissionStatus.Failed,
        CommissionStatusWire.NodeJoinedInterviewIncomplete => CommissionStatus.NodeJoinedInterviewIncomplete,
        _ => throw new InvalidOperationException("The commission status is not one the protocol carries."),
    };
}
