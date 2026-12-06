using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Common;
using Reeve.Application.Repairs;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Plugins.Repairs;

public sealed partial class RepairFlowOrchestrator(
    IPluginFlows flows,
    IServiceScopeFactory scopeFactory,
    ISystemClock clock,
    ILogger<RepairFlowOrchestrator> logger,
    IRepairFlowSessionStore store,
    IReplicaRequestRelay replicaRelay,
    IDataProtectionProvider dataProtectionProvider,
    IKnownSecretRegistry knownSecrets) : IRepairFlowOrchestrator
{
    private readonly FlowAnswerProtector answerProtector = new(dataProtectionProvider, knownSecrets, logger, "repair-flow");

    private const string ClientValueUnsupportedMessage = "Repair flows do not support client-value steps.";

    internal static readonly TimeSpan SubmitTimeout = TimeSpan.FromMinutes(3);

    public async Task<RepairFlowStartResult> StartAsync(Guid userId, Guid issueId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var issue = await scope.ServiceProvider.GetRequiredService<IAlertLookup>().FindAsync(issueId, cancellationToken)
            ?? throw new ArgumentException($"Issue '{issueId}' not found.", nameof(issueId));

        if (issue.State != AlertState.Open)
        {
            throw new InvalidOperationException("Issue is no longer open.");
        }
        if (string.IsNullOrWhiteSpace(issue.Payload.RepairFlowId) || issue.PluginInstanceId is not { } issuePluginInstanceId)
        {
            throw new InvalidOperationException("Issue has no repair flow associated.");
        }

        var pluginInstance = await db.PluginInstances.AsNoTracking().FirstOrDefaultAsync(p => p.Id == issuePluginInstanceId, cancellationToken)
            ?? throw new InvalidOperationException("Plugin instance for the issue is no longer registered.");

        var repairFlowId = issue.Payload.RepairFlowId;
        var startAnswer = await flows.RepairStartAsync(issuePluginInstanceId, pluginInstance.PluginTypeId, repairFlowId, cancellationToken);
        var startStep = startAnswer.Lookup switch
        {
            FlowLookup.Found => startAnswer.Value!,
            FlowLookup.UnknownFlow => throw new InvalidOperationException($"Repair flow '{repairFlowId}' is not registered."),
            _ => throw new InvalidOperationException($"Plugin '{pluginInstance.PluginTypeId}' does not publish repair flows."),
        };

        if (startStep.Mode == ConfigFlowStepMode.ClientValue)
        {
            logger.LogWarning(
                "Repair flow {RepairFlowId} of plugin {PluginTypeId} opens on a client-value step, which repair flows refuse.",
                repairFlowId, pluginInstance.PluginTypeId);
            throw new InvalidOperationException(ClientValueUnsupportedMessage);
        }

        var flowId = GenerateFlowId();
        var session = new RepairFlowSession
        {
            FlowId = flowId,
            UserId = userId,
            IssueId = issueId,
            PluginInstanceId = issuePluginInstanceId,
            PluginTypeId = pluginInstance.PluginTypeId,
            RepairFlowId = repairFlowId,
            CurrentStepId = startStep.Id,
            PriorStepAnswers = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal),
            SensitiveFieldsByStep = SensitiveFieldsOf(startStep),
            LastTouchedAtUtc = clock.UtcNow,
            Owner = replicaRelay.Local,
        };
        await store.CreateAsync(session, cancellationToken);

        LogRepairFlowStartedIssuePlugin(
            logger,
            flowId,
            issueId,
            pluginInstance.PluginTypeId,
            issuePluginInstanceId,
            userId,
            replicaRelay.Local.ReplicaId);

        return new RepairFlowStartResult(flowId, startStep);
    }

    public async Task<RepairFlowSubmitResult> SubmitAsync(
        Guid userId,
        string flowId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        CancellationToken cancellationToken)
    {
        var session = await LoadAndValidateAsync(userId, flowId, cancellationToken);

        if (!string.Equals(session.CurrentStepId, stepId, StringComparison.Ordinal))
        {
            return new RepairFlowSubmitResult.Error("That step is no longer the current step of this repair flow.");
        }

        IPluginHostServices hostSvcs;
        using (var scope = scopeFactory.CreateScope())
        {
            hostSvcs = await scope.ServiceProvider.GetRequiredService<IRepairFlowHostServicesFactory>()
                .CreateAsync(session.PluginInstanceId, cancellationToken)
                .ConfigureAwait(false);
        }

        Dictionary<string, IReadOnlyDictionary<string, object?>> priorView;
        try
        {
            priorView = session.PriorStepAnswers.ToDictionary(
                kvp => kvp.Key,
                kvp => answerProtector.DecryptAnswers(kvp.Value, session.PluginInstanceId, session.FlowId),
                StringComparer.Ordinal);
        }
        catch (InvalidOperationException)
        {
            await store.RemoveAsync(session.FlowId, cancellationToken);
            return new RepairFlowSubmitResult.Error("The repair flow's saved answers can no longer be read. Please start it again.");
        }

        FlowAnswer<ConfigFlowResult> answer;
        try
        {
            var context = new RepairFlowContext
            {
                FlowId = session.FlowId,
                UserId = session.UserId,
                PluginInstanceId = session.PluginInstanceId,
                RepairFlowId = session.RepairFlowId,
                IssueId = session.IssueId,
                PriorStepAnswers = priorView,
                HostServices = hostSvcs,
            };
            answer = await flows.RepairSubmitAsync(session.PluginTypeId, stepId, answers, context, SubmitTimeout, cancellationToken);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            if (ex is OperationCanceledException)
                throw;
            throw new OperationCanceledException(null, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Repair flow {FlowId} SubmitAsync threw for step {StepId}.", LogValue.Safe(session.FlowId), LogValue.Safe(stepId));
            await store.RemoveAsOwnerAsync(session.FlowId, replicaRelay.Local, cancellationToken);
            return new RepairFlowSubmitResult.Error("An internal error occurred. Please try again.");
        }
        finally
        {
            if (hostSvcs is IAsyncDisposable disposable)
                await disposable.DisposeAsync().ConfigureAwait(false);
            else if (hostSvcs is IDisposable syncDisposable)
                syncDisposable.Dispose();
        }

        if (answer.Lookup != FlowLookup.Found)
        {
            await store.RemoveAsync(session.FlowId, cancellationToken);
            return new RepairFlowSubmitResult.Error(answer.Lookup == FlowLookup.UnknownFlow
                ? "Repair flow is no longer registered."
                : "Plugin no longer supports repair flows.");
        }

        var result = answer.Value;
        switch (result)
        {
            case ConfigFlowResult.NextStep { Step.Mode: ConfigFlowStepMode.ClientValue }:
                logger.LogWarning(
                    "Repair flow {RepairFlowId} of plugin {PluginTypeId} returned a client-value step, which repair flows refuse; the flow ended.",
                    session.RepairFlowId, session.PluginTypeId);
                await store.RemoveAsOwnerAsync(session.FlowId, replicaRelay.Local, cancellationToken);
                return new RepairFlowSubmitResult.Error(ClientValueUnsupportedMessage);

            case ConfigFlowResult.NextStep next:
                session.PriorStepAnswers[stepId] = answerProtector.EncryptAnswers(answers, SensitiveFieldsFor(session, stepId));
                var sensitiveFields = new Dictionary<string, HashSet<string>>(
                    session.SensitiveFieldsByStep ?? [], StringComparer.Ordinal);
                if (FlowAnswerProtector.SecretFieldNames(next.Step) is { } nextSecrets)
                {
                    sensitiveFields[next.Step.Id] = nextSecrets;
                }
                await store.SetAsync(
                    session with { CurrentStepId = next.Step.Id, SensitiveFieldsByStep = sensitiveFields, LastTouchedAtUtc = clock.UtcNow },
                    replicaRelay.Local,
                    cancellationToken);
                return new RepairFlowSubmitResult.NextStep(next.Step);

            case ConfigFlowResult.Finish:
                await store.RemoveAsOwnerAsync(session.FlowId, replicaRelay.Local, cancellationToken);
                using (var auditScope = scopeFactory.CreateScope())
                {
                    await ClearIssueAsync(auditScope.ServiceProvider, session, cancellationToken);
                    var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
                    await auditWriter.WriteAsync(
                        new AuditEntry(
                            session.UserId,
                            "repairs.flow.completed",
                            "PluginIssue",
                            session.IssueId,
                            new
                            {
                                pluginInstanceId = session.PluginInstanceId,
                                repairFlowId = session.RepairFlowId,
                                initiatedBy = session.UserId.ToString(),
                            }),
                        cancellationToken);
                }
                return new RepairFlowSubmitResult.Done();

            case ConfigFlowResult.Retry retry:
                await store.SetAsync(session with { LastTouchedAtUtc = clock.UtcNow }, replicaRelay.Local, cancellationToken);
                return new RepairFlowSubmitResult.Retry(retry.Message);

            case ConfigFlowResult.Error error:
                await store.RemoveAsOwnerAsync(session.FlowId, replicaRelay.Local, cancellationToken);
                return new RepairFlowSubmitResult.Error(error.Message);

            case ConfigFlowResult.Poll poll:
                await store.SetAsync(session with { LastTouchedAtUtc = clock.UtcNow }, replicaRelay.Local, cancellationToken);
                return new RepairFlowSubmitResult.Poll(poll.StepId, poll.IntervalMs);

            default:
                await store.RemoveAsOwnerAsync(session.FlowId, replicaRelay.Local, cancellationToken);
                return new RepairFlowSubmitResult.Error("Unsupported result type.");
        }
    }

    private static Dictionary<string, HashSet<string>> SensitiveFieldsOf(ConfigFlowStep step) =>
        FlowAnswerProtector.SecretFieldNames(step) is { } names
            ? new Dictionary<string, HashSet<string>>(StringComparer.Ordinal) { [step.Id] = names }
            : new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

    private static HashSet<string> SensitiveFieldsFor(RepairFlowSession session, string stepId) =>
        session.SensitiveFieldsByStep?.TryGetValue(stepId, out var names) == true ? names : [];

    private async Task ClearIssueAsync(IServiceProvider services, RepairFlowSession session, CancellationToken cancellationToken)
    {
        try
        {
            var issue = await services.GetRequiredService<IAlertLookup>().FindAsync(session.IssueId, cancellationToken);
            if (issue is not null)
            {
                await services.GetRequiredService<IAlertRegistry>().ClearAsync(issue.Fingerprint, clock.UtcNow, cancellationToken: cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Repair flow {FlowId} finished but its issue {IssueId} was not cleared.", session.FlowId, session.IssueId);
        }
    }

    public async Task<FlowPlacement> GetPlacementAsync(Guid userId, string flowId, CancellationToken cancellationToken)
    {
        var session = await LoadAndValidateAsync(userId, flowId, cancellationToken);
        return new FlowPlacement(session.Owner, SubmitTimeout);
    }

    public async Task<Guid> GetIssueIdAsync(Guid userId, string flowId, CancellationToken cancellationToken) =>
        (await LoadAndValidateAsync(userId, flowId, cancellationToken)).IssueId;

    public async Task<bool> TryAdoptAsync(string flowId, ReplicaProcess? from, CancellationToken cancellationToken)
    {
        var local = replicaRelay.Local;
        var change = await store.ChangeOwnerAsync(flowId, from, local, cancellationToken);
        if (change == FlowOwnerChange.Changed)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var loggedFlowId = LogValue.Safe(flowId);
                var previousOwner = from?.ReplicaId ?? "no recorded owner";
                LogRepairFlowAdopted(logger, loggedFlowId, local.ReplicaId, previousOwner);
            }
        }

        return change != FlowOwnerChange.OwnedByAnother;
    }

    public async Task AbortAsync(Guid userId, string flowId, CancellationToken cancellationToken)
    {
        var session = await LoadAndValidateAsync(userId, flowId, cancellationToken);
        await store.RemoveAsync(session.FlowId, cancellationToken);
    }

    private async Task<RepairFlowSession> LoadAndValidateAsync(Guid userId, string flowId, CancellationToken cancellationToken)
    {
        var session = await store.GetAsync(flowId, cancellationToken)
            ?? throw new RepairFlowNotFoundException(flowId);
        if (session.UserId != userId)
        {
            throw new RepairFlowAccessDeniedException(flowId);
        }
        return session;
    }

    private static string GenerateFlowId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Repair flow {FlowId} started for issue {IssueId} (plugin {PluginTypeId}, instance {PluginInstanceId}) by user {UserId} on replica {ReplicaId}.")]
    private static partial void LogRepairFlowStartedIssuePlugin(ILogger logger, string flowId, Guid issueId, string pluginTypeId, Guid pluginInstanceId, Guid userId, string replicaId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Repair flow {FlowId} adopted by {ReplicaId} from {PreviousOwner}.")]
    private static partial void LogRepairFlowAdopted(ILogger logger, string flowId, string replicaId, string previousOwner);
}

public interface IRepairFlowHostServicesFactory
{
    Task<IPluginHostServices> CreateAsync(Guid pluginInstanceId, CancellationToken ct = default);
}
