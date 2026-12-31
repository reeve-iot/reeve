using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Common;
using Reeve.Application.Repairs;
using Reeve.Contracts.Serialization;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Dialogs;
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
    IBackendCluster cluster,
    IDataProtectionProvider dataProtectionProvider,
    IKnownSecretRegistry knownSecrets) : IRepairFlowOrchestrator
{
    private readonly FlowAnswerProtector answerProtector = new(dataProtectionProvider, knownSecrets, logger, "repair-flow");

    private const string ClientValueUnsupportedMessage = "Repair flows do not support client-value steps.";

    private const string DialogKind = "repair";

    private static readonly TimeSpan SubmitTimeout = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan TurnBound = SubmitTimeout + TimeSpan.FromSeconds(10);

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(15);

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
        };
        await DialogOf(flowId).Open(new DialogOpening(DialogKind, userId, Write(session), SessionLifetime));

        LogRepairFlowStarted(logger, flowId, issueId, pluginInstance.PluginTypeId, issuePluginInstanceId, userId);

        return new RepairFlowStartResult(flowId, startStep);
    }

    public async Task<RepairFlowSubmitResult> SubmitAsync(
        Guid userId,
        string flowId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        CancellationToken cancellationToken)
    {
        var dialog = DialogOf(flowId);
        var turn = await dialog.Begin(userId, TurnBound);
        RefuseUnlessGranted(turn.Access, flowId);
        try
        {
            return await RunStepAsync(dialog, turn, stepId, answers, cancellationToken);
        }
        finally
        {
            await dialog.Release(turn.TurnId);
        }
    }

    private async Task<RepairFlowSubmitResult> RunStepAsync(
        IDialogGrain dialog,
        DialogTurn turn,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        CancellationToken cancellationToken)
    {
        var session = Read(turn.StateJson);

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
            await EndAsync(dialog, session.FlowId);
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
            await EndAsync(dialog, session.FlowId);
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
            await EndAsync(dialog, session.FlowId);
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
                await EndAsync(dialog, session.FlowId);
                return new RepairFlowSubmitResult.Error(ClientValueUnsupportedMessage);

            case ConfigFlowResult.NextStep next:
                return await AdvanceAsync(dialog, turn, session, stepId, answers, next.Step);

            case ConfigFlowResult.Finish:
                await EndAsync(dialog, session.FlowId);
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
                return new RepairFlowSubmitResult.Retry(retry.Message);

            case ConfigFlowResult.Error error:
                await EndAsync(dialog, session.FlowId);
                return new RepairFlowSubmitResult.Error(error.Message);

            case ConfigFlowResult.Poll poll:
                return new RepairFlowSubmitResult.Poll(poll.StepId, poll.IntervalMs);

            default:
                await EndAsync(dialog, session.FlowId);
                return new RepairFlowSubmitResult.Error("Unsupported result type.");
        }
    }

    private async Task<RepairFlowSubmitResult> AdvanceAsync(
        IDialogGrain dialog,
        DialogTurn turn,
        RepairFlowSession session,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowStep nextStep)
    {
        session.PriorStepAnswers[stepId] = answerProtector.EncryptAnswers(answers, SensitiveFieldsFor(session, stepId));
        if (FlowAnswerProtector.SecretFieldNames(nextStep) is { } nextSecrets)
        {
            session.SensitiveFieldsByStep[nextStep.Id] = nextSecrets;
        }

        if (!await dialog.Save(turn.TurnId, Write(session with { CurrentStepId = nextStep.Id })))
        {
            throw new RepairFlowNotFoundException(session.FlowId);
        }

        return new RepairFlowSubmitResult.NextStep(nextStep);
    }

    private static Dictionary<string, HashSet<string>> SensitiveFieldsOf(ConfigFlowStep step) =>
        FlowAnswerProtector.SecretFieldNames(step) is { } names
            ? new Dictionary<string, HashSet<string>>(StringComparer.Ordinal) { [step.Id] = names }
            : new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

    private static HashSet<string> SensitiveFieldsFor(RepairFlowSession session, string stepId) =>
        session.SensitiveFieldsByStep.TryGetValue(stepId, out var names) ? names : [];

    private async Task ClearIssueAsync(IServiceProvider services, RepairFlowSession session, CancellationToken cancellationToken)
    {
        try
        {
            var issue = await services.GetRequiredService<IAlertLookup>().FindAsync(session.IssueId, cancellationToken);
            if (issue is not null)
            {
                await new PluginIssueRegistry(session.PluginInstanceId, scopeFactory, clock, logger)
                    .ClearRepairedIssueAsync(issue, session.UserId, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Repair flow {FlowId} finished but its issue {IssueId} was not cleared.", session.FlowId, session.IssueId);
        }
    }

    public async Task<Guid> GetIssueIdAsync(Guid userId, string flowId, CancellationToken cancellationToken)
    {
        var view = await DialogOf(flowId).Peek(userId);
        RefuseUnlessGranted(view.Access, flowId);
        return Read(view.StateJson).IssueId;
    }

    public async Task AbortAsync(Guid userId, string flowId, CancellationToken cancellationToken)
    {
        var dialog = DialogOf(flowId);
        RefuseUnlessGranted((await dialog.Peek(userId)).Access, flowId);
        await EndAsync(dialog, flowId);
    }

    private IDialogGrain DialogOf(string flowId) => cluster.Grains.GetGrain<IDialogGrain>(flowId);

    private static void RefuseUnlessGranted(DialogAccess access, string flowId)
    {
        switch (access)
        {
            case DialogAccess.Gone:
                throw new RepairFlowNotFoundException(flowId);
            case DialogAccess.NotYours:
                throw new RepairFlowAccessDeniedException(flowId);
            case DialogAccess.Busy:
                throw new RepairFlowBusyException(flowId);
        }
    }

    private static async Task EndAsync(IDialogGrain dialog, string flowId)
    {
        if (await dialog.End() is null)
        {
            throw new RepairFlowNotFoundException(flowId);
        }
    }

    private static string Write(RepairFlowSession session) =>
        JsonSerializer.Serialize(session, JsonSerializerOptionsDefaults.CanonicalWire);

    private static RepairFlowSession Read(string stateJson) =>
        JsonSerializer.Deserialize<RepairFlowSession>(stateJson, JsonSerializerOptionsDefaults.CanonicalWire)!;

    private static string GenerateFlowId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Repair flow {FlowId} started for issue {IssueId} (plugin {PluginTypeId}, instance {PluginInstanceId}) by user {UserId}.")]
    private static partial void LogRepairFlowStarted(ILogger logger, string flowId, Guid issueId, string pluginTypeId, Guid pluginInstanceId, Guid userId);
}

public interface IRepairFlowHostServicesFactory
{
    Task<IPluginHostServices> CreateAsync(Guid pluginInstanceId, CancellationToken ct = default);
}
