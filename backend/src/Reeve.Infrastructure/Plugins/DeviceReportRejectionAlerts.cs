using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DeviceReportRejectionAlerts(
    Guid instanceId,
    IPluginIssueRegistry registry,
    IOpenAlertReader openAlerts,
    ISystemClock clock,
    ILogger logger)
{
    public const string Code = "device.report_rejected";
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private const string Kind = "plugin.issue";

    private volatile ConcurrentDictionary<string, string?> open = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1, 1);
    private long nextLoadTicks;
    private int loadedOnce;
    private volatile bool loadFailed;

    public async Task RejectedAsync(string sourceId, string capabilityKey, string reason, CancellationToken cancellationToken)
    {
        var subject = SubjectOf(sourceId);
        var message = MessageOf(sourceId, capabilityKey, reason);
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await LoadIfDueAsync(cancellationToken).ConfigureAwait(false);
                if (open.TryGetValue(subject, out var last) && string.Equals(last, message, StringComparison.Ordinal)) return;
                await registry.RaiseIssueAsync(new IssueReport
                {
                    Code = Code,
                    Severity = IssueSeverity.Warning,
                    Subject = subject,
                    Message = message,
                    FixHint = "Fix the device description the plugin reports. Reeve keeps the last description it stored for this source, " +
                        "and the next valid report for the source clears this alert.",
                    Metadata = new Dictionary<string, object?>
                    {
                        ["sourceId"] = sourceId.Trim(), ["capabilityKey"] = capabilityKey, ["reason"] = reason,
                    },
                }, cancellationToken).ConfigureAwait(false);
                open[subject] = message;
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Plugin instance {InstanceId}: the rejection alert for source {SourceId} was not raised; the next rejected report retries.",
                instanceId, sourceId);
        }
    }

    public async Task ClearAsync(string sourceId, CancellationToken cancellationToken)
    {
        var subject = SubjectOf(sourceId);
        try
        {
            if (!loadFailed && IsLoadFresh() && !open.ContainsKey(subject)) return;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await LoadIfDueAsync(cancellationToken).ConfigureAwait(false);
                if (!loadFailed && !open.ContainsKey(subject)) return;
                await registry.ClearIssueAsync(Code, subject, cancellationToken).ConfigureAwait(false);
                open.TryRemove(subject, out _);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Plugin instance {InstanceId}: the rejection alert for source {SourceId} was not cleared; the next accepted report retries.",
                instanceId, sourceId);
        }
    }

    public static async Task ClearStoredAsync(IPluginIssueRegistry registry, string sourceId, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await registry.ClearIssueAsync(Code, SubjectOf(sourceId), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The rejection alert for removed source {SourceId} was not cleared.", sourceId);
        }
    }

    private bool IsLoadFresh() => Volatile.Read(ref loadedOnce) == 1 && clock.UtcNow.UtcTicks < Interlocked.Read(ref nextLoadTicks);

    private async Task LoadIfDueAsync(CancellationToken cancellationToken)
    {
        if (IsLoadFresh()) return;
        try
        {
            var subjects = await OpenSubjectsAsync(instanceId, openAlerts, cancellationToken).ConfigureAwait(false);
            var loaded = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
            foreach (var subject in subjects) loaded[subject] = open.TryGetValue(subject, out var known) ? known : null;
            open = loaded;
            loadFailed = false;
            Volatile.Write(ref loadedOnce, 1);
            Interlocked.Exchange(ref nextLoadTicks, (clock.UtcNow + RefreshInterval).UtcTicks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            loadFailed = true;
            logger.LogWarning(ex, "Plugin instance {InstanceId}: the open device report rejections could not be read; retrying later.", instanceId);
            Volatile.Write(ref loadedOnce, 1);
            Interlocked.Exchange(ref nextLoadTicks, (clock.UtcNow + RetryInterval).UtcTicks);
        }
    }

    private static async Task<IReadOnlyList<string>> OpenSubjectsAsync(Guid instanceId, IOpenAlertReader openAlerts, CancellationToken cancellationToken)
    {
        var instance = instanceId.ToString("D");
        var rows = await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false);
        var subjects = new List<string>();
        foreach (var row in rows)
        {
            if (row.Parameters.TryGetValue("code", out var code) && code == Code
                && row.Parameters.TryGetValue("pluginInstanceId", out var rowInstance)
                && string.Equals(rowInstance, instance, StringComparison.OrdinalIgnoreCase)
                && row.Parameters.TryGetValue("subject", out var subject) && !string.IsNullOrEmpty(subject))
                subjects.Add(subject);
        }
        return subjects;
    }

    internal static string SubjectOf(string sourceId)
    {
        var trimmed = sourceId.Trim();
        if (trimmed.Length > PluginIssueRegistry.MaxSubjectLength) return trimmed[..PluginIssueRegistry.MaxSubjectLength];
        return Guid.TryParseExact(trimmed, "D", out var dashed) ? dashed.ToString("D")
            : Guid.TryParseExact(trimmed, "N", out var compact) ? compact.ToString("D") : trimmed;
    }

    private static string MessageOf(string sourceId, string capabilityKey, string reason) =>
        string.IsNullOrEmpty(capabilityKey)
            ? $"The device report for source '{sourceId.Trim()}' was not stored: {reason}."
            : $"The device report for source '{sourceId.Trim()}' was not stored: {reason} (capability '{capabilityKey}').";
}
