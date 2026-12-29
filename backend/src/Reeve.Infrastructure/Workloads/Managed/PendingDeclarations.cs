using System.Text.Json;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;

namespace Reeve.Infrastructure.Workloads.Managed;

public sealed record PendingDeclaration(string Fingerprint, string? Code, string? Reason, DateTimeOffset? PendingSinceUtc);

public static class PendingDeclarations
{
    public const string AlertKind = "configuration.pending";

    private const string FeatureParameter = "feature";

    private const string ReplicaParameter = "replica";

    private const int MessageLength = 1900;

    public static async Task<IReadOnlyDictionary<string, PendingDeclaration>> ReadAsync(IOpenAlertReader alerts, CancellationToken cancellationToken) =>
        Among(await alerts.ListOpenAsync([AlertKind], cancellationToken).ConfigureAwait(false));

    public static IReadOnlyDictionary<string, PendingDeclaration> Among(IReadOnlyList<OpenAlertRef> open) =>
        open
            .Where(alert => alert.Parameters.ContainsKey(FeatureParameter) && !alert.Parameters.ContainsKey(ReplicaParameter))
            .ToDictionary(alert => alert.Parameters[FeatureParameter], Pending, StringComparer.Ordinal);

    public static AlertRaiseRequest Alert(string feature, DeclarationRefusal refusal, DateTimeOffset pendingSince, DateTimeOffset now)
    {
        var kind = AlertKindCatalog.All[AlertKind];
        var text = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
        {
            [FeatureParameter] = feature,
            ["reason"] = refusal.Reason.TrimEnd().TrimEnd('.'),
        });
        return new AlertRaiseRequest(
            AlertFingerprint.Create(kind, new Dictionary<string, string?> { [FeatureParameter] = feature }),
            kind.Severity!.Value,
            new AlertPayload(
                text.Length > MessageLength ? text[..MessageLength] : text, null, null, kind.DocumentationPath,
                JsonSerializer.Serialize(new Metadata(refusal.Code, refusal.Reason, pendingSince), JsonSerializerOptions.Web)),
            now);
    }

    private static PendingDeclaration Pending(OpenAlertRef alert)
    {
        var metadata = alert.MetadataJson is { } json ? JsonSerializer.Deserialize<Metadata>(json, JsonSerializerOptions.Web) : null;
        return new PendingDeclaration(alert.Fingerprint, metadata?.Code, metadata?.Reason, metadata?.PendingSinceUtc);
    }

    private sealed record Metadata(string? Code, string? Reason, DateTimeOffset? PendingSinceUtc);
}
