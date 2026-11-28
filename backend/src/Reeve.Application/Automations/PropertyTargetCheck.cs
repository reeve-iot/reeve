using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Application.Automations;

public interface IPropertyTargetDeviceTypes
{
    Task<IReadOnlyDictionary<Guid, DeviceType>> ReadLiveAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken);
}

public sealed record DeviceTargetRefusal(string Code, string Message);

public sealed record PropertyTargetSite<TSite>(TSite Site, PropertyRef Target, PortTerm Argument, ChannelAtom? Channel = null);

public static class PropertyTargetCheck
{
    public static IReadOnlyList<DeviceTargetRefusal> Judge(
        PropertyRef target, PortTerm argument, WorkflowValidationPhase phase, DeviceType? liveDeviceType, ChannelAtom? channel = null)
    {
        if (!PropertyTargets.TryResolveKey(target.Key, out var entry))
            return [new(WorkflowDeviceTargetCodes.PropertyKeyNotInCatalogue,
                $"Property key '{target.Key}' is not a catalogue key a workflow can target.")];

        var refusals = new List<DeviceTargetRefusal>();
        if (liveDeviceType is DeviceType.Unknown)
        {
            if (phase != WorkflowValidationPhase.Admission)
                refusals.Add(new(WorkflowDeviceTargetCodes.DeviceTypeUnknown,
                    $"Device '{target.DeviceId:D}' has no device type yet, so property '{target.Key}' cannot be checked against it."));
        }
        else if (liveDeviceType is { } type && type != entry.DeviceType)
        {
            refusals.Add(new(WorkflowDeviceTargetCodes.PropertyKeyNotInCatalogue,
                $"Property key '{target.Key}' belongs to {entry.DeviceType} devices, but device '{target.DeviceId:D}' is {type}."));
        }

        if (!PortTerm.Parse(entry.Term, PortTermGrammar.Document).Equals(argument))
            refusals.Add(new(WorkflowDeviceTargetCodes.PropertyTypeMismatch,
                $"Property key '{target.Key}' holds {entry.Term}, but the target is {channel?.Name ?? PropertyTargets.PropertyTerm(argument.ToString())}."));
        else if (channel is not null && !channel.Holds(target.Key) && refusals.TrueForAll(r => r.Code != WorkflowDeviceTargetCodes.PropertyKeyNotInCatalogue))
            refusals.Add(new(WorkflowDeviceTargetCodes.PropertyKeyNotInCatalogue,
                $"Property key '{target.Key}' is not a member of the {channel.DeviceType} channel list, which {channel.Name} takes."));

        return refusals;
    }

    public static async Task<IReadOnlyList<(TSite Site, DeviceTargetRefusal Refusal)>> JudgeAsync<TSite>(
        IReadOnlyList<PropertyTargetSite<TSite>> sites, WorkflowValidationPhase phase, IPropertyTargetDeviceTypes devices,
        CancellationToken cancellationToken)
    {
        if (sites.Count == 0)
            return [];

        var ids = sites.Select(site => site.Target.DeviceId).Distinct().ToList();
        var types = await devices.ReadLiveAsync(ids, cancellationToken).ConfigureAwait(false);
        return Judge(sites, phase, types);
    }

    public static IReadOnlyList<(TSite Site, DeviceTargetRefusal Refusal)> Judge<TSite>(
        IReadOnlyList<PropertyTargetSite<TSite>> sites, WorkflowValidationPhase phase, IReadOnlyDictionary<Guid, DeviceType> types) =>
    [
        .. sites.SelectMany(site => Judge(site.Target, site.Argument, phase,
                types.TryGetValue(site.Target.DeviceId, out var type) ? type : null, site.Channel)
            .Select(refusal => (site.Site, refusal))),
    ];

    public static DeviceTargetRefusal Malformed(string reason) => new(WorkflowDeviceTargetCodes.PropertyTargetMalformed, reason);

    public static bool TryReadSiteTerm(string? term, out PortTerm argument, out bool nullable, out ChannelAtom? channel)
    {
        argument = null!;
        nullable = false;
        channel = null;
        if (!PortTerm.TryParse(term, PortTermGrammar.Document, out var parsed, out _)
            || !PropertyTargets.TryReadArgument(parsed, out var inner))
            return false;
        argument = inner;
        nullable = parsed.IsNullable;
        PropertyTargets.TryReadChannelAtom(parsed, out channel);
        return true;
    }
}
