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
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Plugins.Repairs;

public sealed class RepairFlowOrchestrator(
    PluginRegistry pluginRegistry,
    IPluginInstanceManager pluginInstanceManager,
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

    private IReadOnlyCollection<IRepairFlow> ResolveRepairFlows(Guid pluginInstanceId, string pluginTypeId)
    {
        var instanceFactory = pluginInstanceManager.GetRepairFlowFactory(pluginInstanceId);
        if (instanceFactory is not null)
        {
            var flows = instanceFactory.RepairFlows;
            if (flows.Count > 0)
            {
                return flows;
            }
        }
        return PluginCapabilities.Of<IRepairFlowFactory>(pluginRegistry.Find(pluginTypeId)) is { } factory ? factory.RepairFlows : [];
    }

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

        var flows = ResolveRepairFlows(issuePluginInstanceId, pluginInstance.PluginTypeId);
        if (flows.Count == 0)
        {
            throw new InvalidOperationException($"Plugin '{pluginInstance.PluginTypeId}' does not publish repair flows.");
        }
        var flow = flows.FirstOrDefault(f => string.Equals(f.RepairFlowId, issue.Payload.RepairFlowId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Repair flow '{issue.Payload.RepairFlowId}' is not registered.");

        if (flow.StartStep.Mode == ConfigFlowStepMode.ClientValue)
        {
            logger.LogWarning(
                "Repair flow {RepairFlowId} of plugin {PluginTypeId} opens on a client-value step, which repair flows refuse.",
                flow.RepairFlowId, pluginInstance.PluginTypeId);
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
            RepairFlowId = flow.RepairFlowId,
            CurrentStepId = flow.StartStep.Id,
            PriorStepAnswers = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal),
            SensitiveFieldsByStep = SensitiveFieldsOf(flow.StartStep),
            LastTouchedAtUtc = clock.UtcNow,
            Owner = replicaRelay.Local,
        };
        await store.CreateAsync(session, cancellationToken);

        logger.LogInformation(
            "Repair flow {FlowId} started for issue {IssueId} (plugin {PluginTypeId}, instance {PluginInstanceId}) by user {UserId} on replica {ReplicaId}.",
            flowId, issueId, pluginInstance.PluginTypeId, issuePluginInstanceId, userId, replicaRelay.Local.ReplicaId);

        return new RepairFlowStartResult(flowId, flow.StartStep);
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

        IRepairFlow flow;
        IPluginHostServices hostSvcs;
        using (var scope = scopeFactory.CreateScope())
        {
            var flows = ResolveRepairFlows(session.PluginInstanceId, session.PluginTypeId);
            if (flows.Count == 0)
            {
                await store.RemoveAsync(session.FlowId, cancellationToken);
                return new RepairFlowSubmitResult.Error("Plugin no longer supports repair flows.");
            }
            flow = flows.FirstOrDefault(f => string.Equals(f.RepairFlowId, session.RepairFlowId, StringComparison.Ordinal))
                ?? null!;
            if (flow is null)
            {
                await store.RemoveAsync(session.FlowId, cancellationToken);
                return new RepairFlowSubmitResult.Error("Repair flow is no longer registered.");
            }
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

        ConfigFlowResult result;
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
            result = await flow.SubmitAsync(stepId, answers, context, cancellationToken);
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

    private static IReadOnlyCollection<string> SensitiveFieldsFor(RepairFlowSession session, string stepId) =>
        session.SensitiveFieldsByStep?.TryGetValue(stepId, out var names) == true ? names : [];

    private async Task ClearIssueAsync(IServiceProvider services, RepairFlowSession session, CancellationToken cancellationToken)
    {
        try
        {
            var issue = await services.GetRequiredService<IAlertLookup>().FindAsync(session.IssueId, cancellationToken);
            if (issue is not null)
            {
                await services.GetRequiredService<IAlertRegistry>().ClearAsync(issue.Fingerprint, clock.UtcNow, cancellationToken);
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
            logger.LogInformation("Repair flow {FlowId} adopted by {ReplicaId} from {PreviousOwner}.",
                LogValue.Safe(flowId), local.ReplicaId, from?.ReplicaId ?? "no recorded owner");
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
}

public interface IRepairFlowHostServicesFactory
{
    Task<IPluginHostServices> CreateAsync(Guid pluginInstanceId, CancellationToken ct = default);
}
