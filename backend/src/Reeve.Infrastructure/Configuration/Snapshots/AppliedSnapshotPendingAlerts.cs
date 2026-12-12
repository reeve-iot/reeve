using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed class AppliedSnapshotPendingAlerts(IAlertRegistry alerts, IOpenAlertReader open, TimeProvider time, ILogger<AppliedSnapshotPendingAlerts> logger)
{
    public const string KindCode = "configuration.pending";

    public static readonly TimeSpan After = TimeSpan.FromMinutes(15);

    private const int MessageLength = 1900;

    private const string ReplicaParameter = "replica";

    public async Task ReconcileAsync(IReadOnlyList<AppliedSnapshotHead> heads, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var kind = AlertKindCatalog.All[KindCode];
        var openAlerts = (await open.ListOpenAsync([KindCode], cancellationToken).ConfigureAwait(false))
            .Where(item => !item.Parameters.ContainsKey(ReplicaParameter)).ToList();
        var wanted = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var head in heads)
        {
            var (reasons, pendingOld, effectsOld) = ReasonsOf(head, now);
            if (reasons.Count == 0) continue;

            await RaiseAsync(head, kind, reasons, pendingOld, effectsOld, wanted, now, cancellationToken).ConfigureAwait(false);
        }

        await ClearStaleAsync(openAlerts, wanted, now, cancellationToken).ConfigureAwait(false);
    }

    private static (List<string> Reasons, bool PendingOld, bool EffectsOld) ReasonsOf(AppliedSnapshotHead head, DateTimeOffset now)
    {
        var reasons = new List<string>();
        var pendingOld = head is { PendingSha: not null, PendingSince: { } pendingSince } && now - pendingSince >= After;
        if (pendingOld) reasons.Add(head.PendingReason ?? "no reason recorded");
        var effectsOld = head is { EffectsError: not null, EffectsFailingSince: { } failingSince } && now - failingSince >= After;
        if (effectsOld) reasons.Add(head.EffectsError!);
        return (reasons, pendingOld, effectsOld);
    }

    private async Task RaiseAsync(
        AppliedSnapshotHead head, AlertKindDefinition kind, List<string> reasons, bool pendingOld, bool effectsOld,
        Dictionary<string, string> wanted, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["feature"] = head.Feature });
        wanted[head.Feature] = fingerprint.Hash;
        var text = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
        {
            ["feature"] = head.Feature,
            ["reason"] = string.Join("; ", reasons.Select(reason => reason.TrimEnd().TrimEnd('.'))),
        });
        var metadata = JsonSerializer.Serialize(new
        {
            feature = head.Feature,
            code = pendingOld ? head.PendingCode : null,
            pendingSinceUtc = pendingOld ? head.PendingSince : null,
            effectsFailingSinceUtc = effectsOld ? head.EffectsFailingSince : null
        });
        try
        {
            await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, kind.Severity!.Value,
                new AlertPayload(text.Length > MessageLength ? text[..MessageLength] : text, null, null, kind.DocumentationPath, metadata), now),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The {Kind} alert of {Feature} was not raised ({ExceptionType}); the next pass retries.", KindCode, head.Feature, exception.GetType().Name);
        }
    }

    private async Task ClearStaleAsync(
        List<OpenAlertRef> openAlerts, Dictionary<string, string> wanted, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var stale in openAlerts.Where(item => !item.Parameters.TryGetValue("feature", out var feature)
                     || !wanted.TryGetValue(feature, out var current) || !string.Equals(current, item.Fingerprint, StringComparison.Ordinal)))
        {
            try
            {
                await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("The {Kind} alert {Fingerprint} was not cleared ({ExceptionType}); the next pass retries.", KindCode, stale.Fingerprint, exception.GetType().Name);
            }
        }
    }
}
