using System.Text.Json;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Application.Automations;

public static class DeviceSubtypes
{
    private const string Suffix = "Device";

    public static IReadOnlyList<DeviceType> Types { get; } = [.. Enum.GetValues<DeviceType>().Where(type => type != DeviceType.Unknown)];

    public static string NameOf(DeviceType type) => type == DeviceType.Unknown
        ? throw new ArgumentOutOfRangeException(nameof(type), type, "A device with no type yet has no subtype.")
        : $"{type}{Suffix}";

    public static bool TryReadName(string? name, StringComparison comparison, out DeviceType type)
    {
        type = default;
        if (name is null || !name.EndsWith(Suffix, comparison) || name.Length == Suffix.Length)
            return false;
        var member = name[..^Suffix.Length];
        return member.All(char.IsLetter)
            && Enum.TryParse(member, ignoreCase: comparison == StringComparison.OrdinalIgnoreCase, out type)
            && type != DeviceType.Unknown && Enum.IsDefined(type);
    }

    public static bool IsDeviceTerm(string? term)
    {
        var name = term is not null && term.EndsWith('?') ? term[..^1] : term;
        return string.Equals(name, Suffix, StringComparison.Ordinal) || TryReadName(name, StringComparison.Ordinal, out _);
    }
}

public sealed record DeviceSubtypeSite<TSite>(TSite Site, Guid DeviceId, DeviceType Required);

public static class DeviceSubtypeCheck
{
    public static DeviceTargetRefusal? Judge(Guid deviceId, DeviceType required, WorkflowValidationPhase phase, DeviceType? liveDeviceType)
    {
        if (liveDeviceType is null)
            return null;
        if (liveDeviceType == DeviceType.Unknown)
            return phase == WorkflowValidationPhase.Admission
                ? null
                : new(WorkflowDeviceTargetCodes.DeviceTypeUnknown,
                    $"Device '{deviceId:D}' has no device type yet, so it cannot be checked against {DeviceSubtypes.NameOf(required)}.");
        return liveDeviceType == required
            ? null
            : new(WorkflowDeviceTargetCodes.DeviceTypeMismatch,
                $"Device '{deviceId:D}' is {liveDeviceType}, but this input takes a {DeviceSubtypes.NameOf(required)}.");
    }

    public static IReadOnlyList<(TSite Site, DeviceTargetRefusal Refusal)> Judge<TSite>(
        IReadOnlyList<DeviceSubtypeSite<TSite>> sites, WorkflowValidationPhase phase, IReadOnlyDictionary<Guid, DeviceType> types)
    {
        var refused = new List<(TSite, DeviceTargetRefusal)>();
        foreach (var site in sites)
        {
            if (Judge(site.DeviceId, site.Required, phase, types.TryGetValue(site.DeviceId, out var type) ? type : null) is { } refusal)
                refused.Add((site.Site, refusal));
        }

        return refused;
    }

    public static bool TryReadSiteTerm(string? term, out DeviceType required)
    {
        required = default;
        if (!PortTerm.TryParse(term, PortTermGrammar.Document, out var parsed, out _))
            return false;
        var atom = parsed;
        while (atom is { IsCollection: true })
            atom = atom.Arguments[0];
        return atom is { Kind: PortTermKind.Atom } && DeviceSubtypes.TryReadName(atom.Name, StringComparison.Ordinal, out required);
    }

    public static bool TryReadIds(JsonElement value, out IReadOnlyList<Guid> ids)
    {
        ids = [];
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String when Guid.TryParseExact(value.GetString(), "D", out var id):
                ids = [id];
                return true;
            case JsonValueKind.Array:
                var all = new List<Guid>();
                foreach (var item in value.EnumerateArray())
                {
                    if (!TryReadIds(item, out var inner))
                        return false;
                    all.AddRange(inner);
                }

                ids = all;
                return true;
            default:
                return false;
        }
    }
}
