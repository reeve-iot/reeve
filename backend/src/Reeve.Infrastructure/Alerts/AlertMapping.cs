using System.Text.Json;
using Reeve.Domain.Alerts;

namespace Reeve.Infrastructure.Alerts;

internal static class AlertMapping
{
    public static AlertRecord ToRecord(this AlertRow row) => new(
        row.Id, row.Fingerprint, row.Kind,
        JsonSerializer.Deserialize<Dictionary<string, string>>(row.ParametersJson) ?? [],
        row.PluginInstanceId, row.Severity, row.Lifecycle,
        new AlertPayload(row.Message, row.FixHint, row.RepairFlowId, row.DocsUrl, row.MetadataJson),
        row.Active, row.State, row.Occurrence, row.OccurrenceCount, row.FirstSeenAtUtc, row.LastSeenAtUtc, row.ResolvedAtUtc,
        row.AttentionEpoch, row.AttentionSinceUtc, row.AcknowledgedOccurrence, row.AcknowledgedSeverity, row.AcknowledgedBy,
        row.AcknowledgedAtUtc);

    public static AlertSuppression ToRecord(this AlertSuppressionRow row) => new(
        row.Fingerprint, row.Mode, row.Severity, row.UntilUtc, row.SetBy, row.SetAtUtc, row.Note, row.PluginInstanceId);

    public static AlertRow ToRow(this AlertRecord record)
    {
        var row = new AlertRow { Id = record.Id };
        row.CopyFrom(record);
        return row;
    }

    public static void CopyFrom(this AlertRow row, AlertRecord record)
    {
        row.Fingerprint = record.Fingerprint;
        row.Kind = record.Kind;
        var parameters = JsonSerializer.Serialize(record.Parameters);
        if (!AlertRules.SameDocument(row.ParametersJson, parameters))
        {
            row.ParametersJson = parameters;
        }

        row.PluginInstanceId = record.PluginInstanceId;
        row.Severity = record.Severity;
        row.Lifecycle = record.Lifecycle;
        row.Message = record.Payload.Message;
        row.FixHint = record.Payload.FixHint;
        row.RepairFlowId = record.Payload.RepairFlowId;
        row.DocsUrl = record.Payload.DocsUrl;
        if (!AlertRules.SameDocument(row.MetadataJson, record.Payload.MetadataJson))
        {
            row.MetadataJson = record.Payload.MetadataJson;
        }

        row.Active = record.Active;
        row.State = record.State;
        row.Occurrence = record.Occurrence;
        row.OccurrenceCount = record.OccurrenceCount;
        row.FirstSeenAtUtc = record.FirstSeenAtUtc;
        row.LastSeenAtUtc = record.LastSeenAtUtc;
        row.ResolvedAtUtc = record.ResolvedAtUtc;
        row.AttentionEpoch = record.AttentionEpoch;
        row.AttentionSinceUtc = record.AttentionSinceUtc;
        row.AcknowledgedOccurrence = record.AcknowledgedOccurrence;
        row.AcknowledgedSeverity = record.AcknowledgedSeverity;
        row.AcknowledgedBy = record.AcknowledgedBy;
        row.AcknowledgedAtUtc = record.AcknowledgedAtUtc;
    }

    public static void CopyFrom(this AlertSuppressionRow row, AlertSuppression record)
    {
        row.Fingerprint = record.Fingerprint;
        row.Mode = record.Mode;
        row.Severity = record.Severity;
        row.UntilUtc = record.UntilUtc;
        row.SetBy = record.SetBy;
        row.SetAtUtc = record.SetAtUtc;
        row.Note = record.Note;
        row.PluginInstanceId = record.PluginInstanceId;
    }
}
