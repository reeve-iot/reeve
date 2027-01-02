using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class FindingWriter
{
    private const int MaximumLabelLength = 256;

    public static bool Apply(ReeveDbContext db, Guid deviceId, IReadOnlyList<DeviceModelFinding> open,
        DeviceModelFindingEvaluation evaluation, Guid? modelEventId, DateTimeOffset now)
    {
        var errorsChanged = ClearResolved(open, evaluation, now);
        foreach (var item in evaluation.Findings)
            errorsChanged |= ApplyProposal(db, item, open, evaluation, deviceId, modelEventId, now);
        return errorsChanged;
    }

    public static bool ClearAll(IEnumerable<DeviceModelFinding> open, DateTimeOffset now)
    {
        var errorsChanged = false;
        foreach (var finding in open) errorsChanged |= Clear(finding, now);
        return errorsChanged;
    }

    private static bool Clear(DeviceModelFinding finding, DateTimeOffset now)
    {
        finding.Clear(now);
        return finding.Severity == FindingSeverity.Error;
    }

    private static bool ClearResolved(IReadOnlyList<DeviceModelFinding> open, DeviceModelFindingEvaluation evaluation, DateTimeOffset now)
    {
        var desiredKeys = evaluation.Findings.Select(item => (item.Reference.ObjectType, item.Reference.ObjectId, item.Reference.Reference)).ToHashSet();
        var evaluatedKeys = EvaluatedKeys(open, evaluation);
        return ClearAll(open.Where(finding =>
            (evaluation.Scope == ScanScope.Complete
                || evaluatedKeys.Contains(new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference)))
            && !desiredKeys.Contains((finding.ObjectType, finding.ObjectId, finding.Reference))), now);
    }

    private static IReadOnlySet<DeviceModelReferenceKey> EvaluatedKeys(IReadOnlyList<DeviceModelFinding> open, DeviceModelFindingEvaluation evaluation) =>
        evaluation.Scope switch
        {
            ScanScope.Complete => open.Select(finding => new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference)).ToHashSet(),
            ScanScope.References => evaluation.EvaluatedReferences,
            _ => evaluation.EvaluatedReferences.Concat(open.Where(finding => evaluation.ObjectType is null
                    || (finding.ObjectType == evaluation.ObjectType && finding.ObjectId == evaluation.ObjectId))
                .Select(finding => new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference))).ToHashSet(),
        };

    private static bool ApplyProposal(ReeveDbContext db, DeviceModelFindingProposal item, IReadOnlyList<DeviceModelFinding> open,
        DeviceModelFindingEvaluation evaluation, Guid deviceId, Guid? modelEventId, DateTimeOffset now)
    {
        var existing = open.FirstOrDefault(finding => finding.ObjectType == item.Reference.ObjectType
            && finding.ObjectId == item.Reference.ObjectId && finding.Reference == item.Reference.Reference);
        var keepRenumbered = existing?.Code == "device.channel.renumbered"
            && item.Code is "device.channel.missing" or "device.channel.renumbered";
        var (code, message, proposed) = keepRenumbered
            ? (existing!.Code, existing.Message, existing.ChannelLabel ?? item.ChannelLabel)
            : (item.Code, item.Message, item.ChannelLabel);
        var channelLabel = Bounded(proposed);
        var severity = item.Severity;
        if (existing is { Severity: FindingSeverity.Error } && item.Severity == FindingSeverity.Warning && existing.Code != item.Code) return false;
        if (existing is not null && existing.Code == code)
            return Reraise(existing, evaluation, severity, message, keepRenumbered ? null : modelEventId, channelLabel);
        var replaced = existing is not null && Clear(existing, now);
        db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), deviceId, item.Reference.ObjectType,
            item.Reference.ObjectId, item.Reference.Reference, code, message, severity, modelEventId, now, channelLabel));
        return replaced || severity == FindingSeverity.Error;
    }

    private static string? Bounded(string? label) =>
        label is { Length: > MaximumLabelLength } overlong ? overlong[..MaximumLabelLength] : label;

    private static bool Reraise(DeviceModelFinding existing, DeviceModelFindingEvaluation evaluation, FindingSeverity severity,
        string message, Guid? eventId, string? channelLabel)
    {
        var before = (existing.Severity, existing.Message);
        var keep = evaluation.KeepExistingSeverity || existing.Severity == FindingSeverity.Error;
        existing.Reraise(keep ? existing.Severity : severity, message, eventId, channelLabel);
        return existing.Severity == FindingSeverity.Error && before != (existing.Severity, existing.Message);
    }
}
