using System.Text.Json;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;

namespace Reeve.Infrastructure.Alerts;

internal static class AlertRaiseValidator
{
    public const int MessageLength = 2000;
    public const int FixHintLength = 4000;
    public const int RepairFlowIdLength = 128;
    public const int DocsUrlLength = 2000;

    public static AlertKindDefinition Validate(AlertRaiseRequest request, int countDelta)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Fingerprint);
        ArgumentNullException.ThrowIfNull(request.Payload);
        if (countDelta < 1) throw new ArgumentOutOfRangeException(nameof(countDelta));
        if (!AlertKindCatalog.All.TryGetValue(request.Fingerprint.Kind, out var kind))
            throw new ArgumentException($"Alert kind '{request.Fingerprint.Kind}' is not a catalogue entry.", nameof(request));
        if (!Enum.IsDefined(request.Severity)) throw new ArgumentException("Unknown alert severity.", nameof(request));
        if (kind.Severity is { } fixedSeverity && fixedSeverity != request.Severity)
            throw new ArgumentException($"Alert kind '{kind.Code}' has a fixed severity.", nameof(request));
        if (request.RaisedAtUtc.Offset != TimeSpan.Zero) throw new ArgumentException("RaisedAtUtc must be UTC.", nameof(request));

        var payload = request.Payload;
        if (string.IsNullOrWhiteSpace(payload.Message)) throw new ArgumentException("An alert needs a message.", nameof(request));
        RequireText(payload.Message, MessageLength, "Message");
        RequireText(payload.FixHint, FixHintLength, "FixHint");
        RequireText(payload.RepairFlowId, RepairFlowIdLength, "RepairFlowId");
        RequireText(payload.DocsUrl, DocsUrlLength, "DocsUrl");
        if (payload.MetadataJson is { } metadata)
        {
            if (metadata.Contains('\0')) throw new ArgumentException("MetadataJson must not contain a NUL character.", nameof(request));
            try { using var _ = JsonDocument.Parse(metadata); }
            catch (JsonException exception) { throw new ArgumentException("MetadataJson must be valid JSON.", nameof(request), exception); }
        }

        return kind;
    }

    private static void RequireText(string? value, int limit, string name)
    {
        if (value is null) return;
        if (value.Length > limit) throw new ArgumentException($"{name} must not exceed {limit} characters.", "request");
        if (value.Contains('\0')) throw new ArgumentException($"{name} must not contain a NUL character.", "request");
    }
}
