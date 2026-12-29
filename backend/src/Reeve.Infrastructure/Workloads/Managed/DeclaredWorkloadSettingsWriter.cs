using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.Managed;

public sealed partial class DeclaredWorkloadSettingsWriter(
    IServiceScopeFactory scopes,
    IManagedWorkloadSettings managed,
    DeclaredWorkloadSettingsReader declarations,
    ManagedWorkloadJudgement judgement,
    IConfigView<OpenAlertState> openAlerts,
    IConfigView<WorkloadSettingsSnapshot> settings,
    TimeProvider time,
    ILogger<DeclaredWorkloadSettingsWriter> logger)
{
    private bool consentOwed;

    public async Task ApplyAsync(CancellationToken cancellationToken)
    {
        var refusals = new Dictionary<string, DeclarationRefusal>(StringComparer.Ordinal);
        var waiting = await DeclaredPartsAsync(refusals, cancellationToken).ConfigureAwait(false);
        bool anyWritten;
        do
        {
            anyWritten = false;
            foreach (var part in waiting.ToArray())
            {
                var (written, refusal) = await ApplyAsync(part, cancellationToken).ConfigureAwait(false);
                anyWritten |= written;
                if (refusal is not null)
                {
                    refusals[part.Feature] = refusal;
                    continue;
                }

                refusals.Remove(part.Feature);
                waiting.Remove(part);
            }
        }
        while (anyWritten && waiting.Count > 0);

        await ReportAsync(refusals, cancellationToken).ConfigureAwait(false);
        if (consentOwed)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IWorkloadConsentEnforcer>().EnforceAllAsync(cancellationToken).ConfigureAwait(false);
            consentOwed = false;
        }
    }

    private async Task<List<DeclaredPart>> DeclaredPartsAsync(Dictionary<string, DeclarationRefusal> refusals, CancellationToken cancellationToken)
    {
        var parts = new List<DeclaredPart>();
        if (managed.OrchestratorManaged)
        {
            var (declared, problem) = await declarations.OrchestratorAsync(cancellationToken).ConfigureAwait(false);
            if (declared is null) refusals[FeatureKeys.WorkloadOrchestrator] = new DeclarationRefusal(DeclarationRefusal.InvalidCode, problem!);
            else parts.Add(SelectionPart(declared));
        }

        if (managed.ProvidersManaged)
        {
            var (declared, problem) = await declarations.ProvidersAsync(cancellationToken).ConfigureAwait(false);
            if (declared is null) refusals[FeatureKeys.WorkloadProviders] = new DeclarationRefusal(DeclarationRefusal.InvalidCode, problem!);
            else parts.Add(ProvidersPart(declared));
        }

        return parts;
    }

    private DeclaredPart SelectionPart(DeclaredWorkloadOrchestrator declared) => new(
        FeatureKeys.WorkloadOrchestrator,
        WorkloadSettingsParts.Selection,
        stored => stored.WithSelection(ManagedWorkloadProjection.Selection(declared)),
        (stored, proposed) => stored.SameSelection(proposed),
        cancellationToken => judgement.JudgeSelectionAsync(declared, cancellationToken));

    private DeclaredPart ProvidersPart(DeclaredWorkloadProviders declared) => new(
        FeatureKeys.WorkloadProviders,
        WorkloadSettingsParts.Providers,
        stored => stored with
        {
            Providers = ManagedWorkloadProjection.Entries(declared),
            ConfiguredProviders = ManagedWorkloadProjection.ConfiguredProviders(declared),
        },
        (stored, proposed) => stored.SameProviders(proposed),
        cancellationToken => judgement.JudgeProvidersAsync(declared, cancellationToken));

    private async Task<(bool Written, DeclarationRefusal? Refusal)> ApplyAsync(DeclaredPart part, CancellationToken cancellationToken)
    {
        if (settings.TryGet() is { } snapshot && Unchanged(part, GatewayUrlsInDocument.With(snapshot.Library, snapshot.Gateway)))
        {
            return (false, null);
        }

        await using (var scope = scopes.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkloadSettingsStore>();
            await using var write = await scope.ServiceProvider.GetRequiredService<WorkloadSettingsWriteScope>()
                .BeginAsync(cancellationToken).ConfigureAwait(false);
            var stored = await store.LoadAsync(cancellationToken).ConfigureAwait(false) ?? WorkloadSettingsDefaults.Initial();
            var proposed = part.Propose(stored);
            if (Unchanged(part, stored)) return (false, null);

            if (ManagedWorkloadJudgement.RefusalOf(await part.JudgeAsync(cancellationToken).ConfigureAwait(false)) is { } refusal) return (false, refusal);

            await store.SaveAsync(proposed, part.Rows, cancellationToken).ConfigureAwait(false);
            await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        consentOwed = true;
        LogApplied(logger, part.Feature);
        return (true, null);
    }

    private static bool Unchanged(DeclaredPart part, WorkloadOrchestratorSettings stored) =>
        part.Same(WorkloadSettingsRows.From(stored), WorkloadSettingsRows.From(part.Propose(stored)));

    private async Task ReportAsync(Dictionary<string, DeclarationRefusal> refusals, CancellationToken cancellationToken)
    {
        if (openAlerts.TryGet() is not { } remembered)
        {
            return;
        }

        var reported = PendingDeclarations.Among(remembered.Open([PendingDeclarations.AlertKind]));
        await using var scope = scopes.CreateAsyncScope();
        var alerts = scope.ServiceProvider.GetRequiredService<IAlertRegistry>();
        var now = time.GetUtcNow();
        foreach (var feature in new[] { FeatureKeys.WorkloadProviders, FeatureKeys.WorkloadOrchestrator })
        {
            var open = reported.GetValueOrDefault(feature);
            if (!refusals.TryGetValue(feature, out var refusal))
            {
                if (open is not null) await alerts.ClearAsync(open.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (open?.Code == refusal.Code && open.Reason == refusal.Reason) continue;
            LogRefused(logger, feature, refusal.Code, refusal.Reason);
            await alerts.RaiseAsync(PendingDeclarations.Alert(feature, refusal, open?.PendingSinceUtc ?? now, now), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The declared configuration of {Feature} was written to the workload settings.")]
    private static partial void LogApplied(ILogger logger, string feature);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The declared configuration of {Feature} is not applied ({Code}): {Reason}")]
    private static partial void LogRefused(ILogger logger, string feature, string code, string reason);

    private sealed record DeclaredPart(
        string Feature,
        WorkloadSettingsParts Rows,
        Func<WorkloadOrchestratorSettings, WorkloadOrchestratorSettings> Propose,
        Func<WorkloadSettingsRows, WorkloadSettingsRows, bool> Same,
        Func<CancellationToken, Task<WorkloadSettingsVerdict>> JudgeAsync);
}
