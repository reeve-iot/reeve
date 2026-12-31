using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Applications;

public interface IApplicationConsentEnforcer
{
    Task EnforceAllAsync(CancellationToken cancellationToken);

    Task<bool> TryEnforceAsync(Guid applicationId, string displayName, CancellationToken cancellationToken);

    Task EnforceAsync(Guid applicationId, CancellationToken cancellationToken);
}

public sealed partial class ApplicationConsentEnforcer(
    ReeveDbContext db,
    IApplicationTypeCatalog catalog,
    IWorkloadRequirementsService requirements,
    IWorkloadLifecycleService lifecycle,
    IWorkloadInstanceRepository workloadInstances,
    IActiveWorkloadIntentProvider activeIntents,
    IServiceScopeFactory scopes,
    ILogger<ApplicationConsentEnforcer> logger) : IApplicationConsentEnforcer
{
    private static readonly IReadOnlyDictionary<string, string?> NoValues =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    public async Task EnforceAllAsync(CancellationToken cancellationToken)
    {
        var applications = await db.WorkloadApplications.AsNoTracking()
            .OrderBy(application => application.Id)
            .Select(application => new { application.Id, application.DisplayName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var application in applications)
        {
            await TryEnforceAsync(application.Id, application.DisplayName, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> TryEnforceAsync(Guid applicationId, string displayName, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IApplicationConsentEnforcer>()
                .EnforceAsync(applicationId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotEvaluated(logger, displayName, applicationId, exception);
            return false;
        }
    }

    public async Task EnforceAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        var rowIds = (await workloadInstances.ListByPluginInstanceAsync(applicationId, cancellationToken).ConfigureAwait(false))
            .Select(row => row.Id)
            .ToArray();
        await WorkloadInstanceWriteRetry.ExecuteAsync(
            workloadInstances,
            rowIds,
            async () =>
            {
                var application = await db.WorkloadApplications.AsNoTracking()
                    .SingleOrDefaultAsync(stored => stored.Id == applicationId, cancellationToken).ConfigureAwait(false);
                if (application is not null)
                {
                    await EnforceAttemptAsync(application, cancellationToken).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task EnforceAttemptAsync(WorkloadApplication application, CancellationToken cancellationToken)
    {
        if (await activeIntents.GetActiveIntentIdAsync(application.Id, cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }

        if (!application.IsEnabled)
        {
            LogHoldingStopped(logger, application.Id);
            await lifecycle.SuspendAsync(application.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (catalog.Find(application.TypeId) is not { } type)
        {
            LogUnknownType(logger, application.Id, application.TypeId);
            await lifecycle.SuspendAsync(application.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        var rows = await workloadInstances.ListByPluginInstanceAsync(application.Id, cancellationToken).ConfigureAwait(false);
        var violations = new List<string>();
        var judged = 0;
        foreach (var row in rows.Where(row => row.State != WorkloadInstanceState.Terminating))
        {
            var judgement = await JudgeAsync(application, type, row, cancellationToken).ConfigureAwait(false);
            if (judgement is RowJudgement.Unread)
            {
                continue;
            }

            judged++;
            if (judgement is RowJudgement.Uncovered uncovered)
            {
                violations.Add(uncovered.Violation);
            }
        }

        if (violations.Count > 0)
        {
            LogHoldingUncovered(logger, application.Id, application.TypeId, string.Join("; ", violations));
            await lifecycle.SuspendAsync(application.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (judged > 0)
        {
            await lifecycle.ResumeAsync(application.Id, cancellationToken).ConfigureAwait(false);
        }
        else if (rows.Any(row => row.State != WorkloadInstanceState.Terminating))
        {
            LogNothingJudged(logger, application.Id, application.TypeId);
        }
    }

    private abstract record RowJudgement
    {
        private RowJudgement()
        {
        }

        public sealed record Unread : RowJudgement;

        public sealed record Covered : RowJudgement;

        public sealed record Uncovered(string Violation) : RowJudgement;
    }

    private async Task<RowJudgement> JudgeAsync(
        WorkloadApplication application,
        ApplicationType type,
        WorkloadInstance row,
        CancellationToken cancellationToken)
    {
        var read = await requirements.ForParameterEditAsync(row.Id, NoValues, cancellationToken).ConfigureAwait(false);
        if (read is not { Status: WorkloadRequirementsStatus.Found, Read: { } facts }
            || !facts.After.TryGetValue(row.WorkloadId, out var desired))
        {
            return new RowJudgement.Unread();
        }

        application.ConsentedProfile.Workloads.TryGetValue(row.WorkloadId, out var consented);
        var manifest = type.Deployment.Workloads.FirstOrDefault(workload => workload.Id == row.WorkloadId);
        var decision = WorkloadConsentGate.Evaluate(
            desired,
            consented,
            neverDeployed: row.Provider is null,
            desiredIsPrivileged: manifest is not null && WorkloadConsentGate.IsPrivileged(manifest));
        if (decision.Kind == WorkloadConsentDecisionKind.Allowed)
        {
            return new RowJudgement.Covered();
        }

        return new RowJudgement.Uncovered(decision.Violations.Count > 0
            ? $"'{row.WorkloadId}': {string.Join(", ", decision.Violations)}"
            : $"'{row.WorkloadId}': {decision.Kind}");
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The consent of application '{ApplicationName}' ({ApplicationId}) could not be checked, so its workloads are left as they are. It is checked again when the application is started or stopped, after an update of it and when Reeve starts.")]
    private static partial void LogNotEvaluated(ILogger logger, string applicationName, Guid applicationId, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Holding the workloads of stopped application {ApplicationId}.")]
    private static partial void LogHoldingStopped(ILogger logger, Guid applicationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Holding the workloads of application {ApplicationId}: this build of Reeve has no application type '{TypeId}'. Remove the application or run a build that has the type.")]
    private static partial void LogUnknownType(ILogger logger, Guid applicationId, string typeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Holding the workloads of application {ApplicationId} ('{TypeId}'): the consent recorded at its deployment does not cover them ({Violations}). Remove the application and deploy it again to consent to what it requires now.")]
    private static partial void LogHoldingUncovered(ILogger logger, Guid applicationId, string typeId, string violations);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workloads of application {ApplicationId} ('{TypeId}') were left as they are: what they require could not be read, so they could not be checked against the consent recorded at its deployment. See the workloads' diagnostics, then start the application again.")]
    private static partial void LogNothingJudged(ILogger logger, Guid applicationId, string typeId);
}
