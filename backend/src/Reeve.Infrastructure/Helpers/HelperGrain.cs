using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Helpers;

[KeepAlive, PreferLocalPlacement]
internal sealed partial class HelperGrain(
    IHelperEvaluator evaluator,
    IApplicationScopes scopes,
    IApplicationClock clock,
    HelperValueWriter writer,
    ISiloStatusOracle silos,
    IMachineRunStore runs,
    WorkflowRunCalls calls,
    ILogger<HelperGrain> logger) : Grain, IHelperGrain, IGrainMigrationParticipant
{
    private const string WaitingRequest = "waitingRequest";
    private const string LateReports = "lateReports";

    internal const string ClaimSql = """
        UPDATE automation.helpers SET value_version = value_version + {1}
        WHERE "Id" = {0}
        RETURNING "Name", "AttachedToLogicalDeviceId", "ExpressionBody", "EvaluationDebounceMs", "Type", "ResultType",
            "ConfigJson"::text AS "ConfigJson", "ValueJson", "UpdatedAtUtc", "LastEvaluationStatus", "LastEvaluationDetail",
            "LastEvaluationStatusChangedAtUtc", value_version AS "Version"
        """;

    private readonly HelperEvaluationWindow window = new(clock.Time);
    private readonly CancellationTokenSource deactivating = new();
    private readonly Dictionary<Guid, long> waiting = [];
    private CancellationToken hostStopping;
    private Task pass = Task.CompletedTask;
    private IGrainTimer? windowEnd;
    private bool hasMoved;
    private State? state;
    private IConfigView<HelperState> view = null!;
    private InfrastructureDeviceStateFeed feed = null!;
    private ISystemClock systemClock = null!;
    private IHelperRealtimeNotifier realtime = null!;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        var services = scope.ServiceProvider;
        hostStopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        view = services.GetRequiredService<IConfigView<HelperState>>();
        feed = services.GetRequiredService<InfrastructureDeviceStateFeed>();
        systemClock = services.GetRequiredService<ISystemClock>();
        realtime = services.GetRequiredService<IHelperRealtimeNotifier>();
        foreach (var waiter in await runs.FindWaitersAsync([HelperWaitKey.Of(this.GetPrimaryKey())], cancellationToken))
        {
            Wait(waiter.ExecutionId, waiter.WaitSequence);
        }

        var known = Known();
        var claimed = await services.GetRequiredService<ReeveDbContext>().Database
            .SqlQueryRaw<ClaimedRow>(ClaimSql, this.GetPrimaryKey(), Helper.ValueVersionLeap)
            .ToListAsync(cancellationToken);
        if (claimed.Count == 1)
        {
            state = new State(this.GetPrimaryKey(), claimed[0], known);
            if (HasExpression(state) && !hostStopping.IsCancellationRequested)
            {
                window.Request();
            }

            AskWaitingRuns();
            EvaluateWhenDue();
        }
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        await deactivating.CancelAsync();
        try
        {
            await pass.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogEndedWhileBusy(logger, this.GetPrimaryKey());
        }
        finally
        {
            await StoreHeldAsync(cancellationToken);
            deactivating.Dispose();
        }
    }

    public void OnDehydrate(IDehydrationContext dehydrationContext)
    {
        dehydrationContext.TryAddValue(WaitingRequest, true);
        dehydrationContext.TryAddValue(LateReports, window.LateReports());
    }

    public void OnRehydrate(IRehydrationContext rehydrationContext)
    {
        if (rehydrationContext.TryGetValue(WaitingRequest, out bool isWaiting) && isWaiting)
        {
            hasMoved = true;
            window.Request();
            if (rehydrationContext.TryGetValue(LateReports, out Dictionary<Guid, DateTimeOffset>? late))
            {
                foreach (var (deviceOrHelperId, reportedAtUtc) in late)
                {
                    window.Request(deviceOrHelperId, reportedAtUtc);
                }
            }
        }
    }

    public Task<HelperAnswer> ReadAsync() => Task.FromResult<HelperAnswer>(state is null ? Unknown() : Held(state));

    public async Task<HelperAnswer> SetAsync(string valueJson)
    {
        if (state is null)
        {
            return Unknown();
        }

        string graded;
        try
        {
            graded = HelperValueGrading.ValidateAndCoerceValue(state.Type, valueJson, Current(state).ConfigJson);
        }
        catch (HelperInvalidValueDomainException refusal)
        {
            return new HelperAnswer.InvalidValue(refusal.Message);
        }

        var previous = state.ValueJson;
        var now = systemClock.UtcNow;
        state.ValueJson = graded;
        state.UpdatedAtUtc = now;
        Offer(state);
        return await AnnounceAsync(state, previous, now);
    }

    public async Task<HelperAnswer> IncrementAsync(long delta)
    {
        if (state is null)
        {
            return Unknown();
        }

        if (state.Type != HelperType.Counter)
        {
            return new HelperAnswer.NotACounter(Current(state).Definition.Name, state.Type);
        }

        var previous = state.ValueJson;
        var now = systemClock.UtcNow;
        state.ValueJson = HelperValueGrading.Increment(previous, delta, Current(state).ConfigJson);
        state.UpdatedAtUtc = now;
        Offer(state);
        return state.ValueJson == previous ? Held(state) : await AnnounceAsync(state, previous, now);
    }

    public async Task SourceSwitchedAsync(Guid logicalDeviceId, DateTimeOffset? lateReportAtUtc = null)
    {
        await using (var scope = scopes.Open())
        {
            scope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>().EvictLocal(logicalDeviceId);
        }

        await InputsChangedAsync(logicalDeviceId, lateReportAtUtc);
    }

    public Task InputsChangedAsync(Guid? deviceOrHelperId = null, DateTimeOffset? lateReportAtUtc = null)
    {
        if (state is null)
        {
            LogNotFound(logger, this.GetPrimaryKey());
            DeactivateOnIdle();
            return Task.CompletedTask;
        }

        if (NewRecord(state) is { } record && !HasTypeOf(state, record))
        {
            DeactivateOnIdle();
            return Task.CompletedTask;
        }

        window.Request(deviceOrHelperId, lateReportAtUtc);
        EvaluateWhenDue();
        return Task.CompletedTask;
    }

    public async Task ResetAsync()
    {
        await deactivating.CancelAsync();
        await pass;
        await StoreHeldAsync(CancellationToken.None);
        AskWaitingRuns();
        DeactivateOnIdle();
    }

    public Task AttachAsync(Guid executionId, long waitSequence)
    {
        if (state is null)
        {
            DeactivateOnIdle();
            return Task.CompletedTask;
        }

        Wait(executionId, waitSequence);
        return Task.CompletedTask;
    }

    public Task DetachAsync(Guid executionId, long waitSequence)
    {
        if (state is null)
        {
            DeactivateOnIdle();
            return Task.CompletedTask;
        }

        if (waiting.TryGetValue(executionId, out var held) && held == waitSequence)
        {
            waiting.Remove(executionId);
        }

        return Task.CompletedTask;
    }

    public Task RefusedAsync(long version)
    {
        if (state is null || version > state.ClaimedVersion)
        {
            DeactivateOnIdle();
        }

        return Task.CompletedTask;
    }

    private void Wait(Guid executionId, long waitSequence)
    {
        if (!waiting.TryGetValue(executionId, out var held) || waitSequence >= held)
        {
            waiting[executionId] = waitSequence;
        }
    }

    private void AskWaitingRuns()
    {
        var key = HelperWaitKey.Of(this.GetPrimaryKey());
        foreach (var (executionId, waitSequence) in waiting)
        {
            calls.Deliver(
                GrainFactory.GetGrain<IWorkflowRunGrain>(executionId),
                executionId,
                new WorkflowRunDelivery(key, waitSequence, null, null));
        }
    }

    private static bool HasExpression(State held) =>
        held.Type == HelperType.ExpressionDerived && !string.IsNullOrWhiteSpace(held.Definition.ExpressionBody);

    private HelperAnswer.Unknown Unknown()
    {
        DeactivateOnIdle();
        return new HelperAnswer.Unknown();
    }

    private static HelperAnswer.Held Held(State held) => new HelperAnswer.Held(new HelperReading(
        held.Type, held.ResultType, held.ValueJson, held.UpdatedAtUtc, held.Status, held.Detail, held.StatusChangedAtUtc,
        held.Version));

    private HelperRecord? Known() => view.TryGet()?.Helpers.GetValueOrDefault(this.GetPrimaryKey());

    private State Current(State held)
    {
        if (NewRecord(held) is { } record && HasTypeOf(held, record))
        {
            held.Adopt(record);
        }

        return held;
    }

    private HelperRecord? NewRecord(State held) =>
        Known() is { } known && !ReferenceEquals(known, held.Known) ? known : null;

    private static bool HasTypeOf(State held, HelperRecord record) =>
        record.Type == held.Type && record.ResultType == held.ResultType;

    private void Offer(State held)
    {
        var definition = Current(held).Definition;
        var id = this.GetPrimaryKey();
        var version = ++held.Version;
        writer.Offer(
            new HelperValueRow(
                id, definition.Name, held.Type, held.ResultType, version, held.ValueJson, held.UpdatedAtUtc, held.Status,
                held.Detail, held.StatusChangedAtUtc),
            changed: true);
        realtime.ValueChanged(definition.AttachedDeviceId, new HelperValueChangedEvent(
            id, held.ValueJson, held.Status.ToString(), held.Detail, held.UpdatedAtUtc, held.StatusChangedAtUtc, version));
    }

    private Task ApplyAsync(State held, HelperEvaluation evaluation)
    {
        if (evaluation.Status is not { } status)
        {
            return Task.CompletedTask;
        }

        var now = systemClock.UtcNow;
        var detail = string.IsNullOrWhiteSpace(evaluation.Detail) ? null : evaluation.Detail.Trim();
        var statusMoved = held.Status != status || held.Detail != detail;
        if (statusMoved)
        {
            held.Status = status;
            held.Detail = detail;
            held.StatusChangedAtUtc = now;
        }

        var previous = held.ValueJson;
        var valueMoved = evaluation.ValueJson is { } next && next != previous;
        if (valueMoved)
        {
            held.ValueJson = evaluation.ValueJson!;
            held.UpdatedAtUtc = now;
        }

        if (statusMoved || valueMoved)
        {
            Offer(held);
        }

        if (!valueMoved)
        {
            return Task.CompletedTask;
        }

        AskWaitingRuns();
        return PublishAsync(held, previous, now, window.LateReportAtUtc(evaluation.FreshDevices));
    }

    private async Task<HelperAnswer> AnnounceAsync(State held, string previous, DateTimeOffset capturedAtUtc)
    {
        var answer = Held(held);
        var changed = held.ValueJson != previous;
        if (hostStopping.IsCancellationRequested)
        {
            answer = answer with { Unannounced = Change(held, previous, capturedAtUtc) };
        }
        else
        {
            await PublishAsync(held, previous, capturedAtUtc, lateReportAtUtc: null);
        }

        if (changed)
        {
            AskWaitingRuns();
        }

        return answer;
    }

    private Task PublishAsync(State held, string previous, DateTimeOffset capturedAtUtc, DateTimeOffset? lateReportAtUtc) =>
        Change(held, previous, capturedAtUtc).TryPublishAsync(feed, this.GetPrimaryKey(), lateReportAtUtc, logger);

    private HelperChange Change(State held, string previous, DateTimeOffset capturedAtUtc)
    {
        var definition = Current(held).Definition;
        return new HelperChange(definition.Name, definition.AttachedDeviceId, previous, held.ValueJson, capturedAtUtc);
    }

    private async Task StoreHeldAsync(CancellationToken cancellationToken)
    {
        try
        {
            await writer.FlushAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            var id = this.GetPrimaryKey();
            if (writer.Holds(id))
            {
                LogEndsWithoutStore(logger, exception, id);
            }
        }
    }

    private void EvaluateWhenDue()
    {
        if (state is null || window.Wait is not { } wait || deactivating.IsCancellationRequested)
        {
            return;
        }

        if (hostStopping.IsCancellationRequested)
        {
            LeaveStoppingReplica();
        }
        else if (wait == TimeSpan.Zero)
        {
            pass = EvaluateAsync(state);
        }
        else
        {
            EvaluateAfter(wait);
        }
    }

    private void LeaveStoppingReplica()
    {
        var others = silos.GetApproximateSiloStatuses(onlyActive: true).Keys.Where(silo => !silo.Equals(silos.SiloAddress)).ToArray();
        if (hasMoved || others.Length == 0)
        {
            DeactivateOnIdle();
            return;
        }

        RequestContext.Set(IPlacementDirector.PlacementHintKey, others[Random.Shared.Next(others.Length)]);
        try
        {
            MigrateOnIdle();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    private void EvaluateAfter(TimeSpan wait)
    {
        DelayDeactivation(wait);
        if (windowEnd is null)
        {
            windowEnd = this.RegisterGrainTimer(EndWindowAsync, new GrainTimerCreationOptions(wait, Timeout.InfiniteTimeSpan));
        }
        else
        {
            windowEnd.Change(wait, Timeout.InfiniteTimeSpan);
        }
    }

    private Task EndWindowAsync(CancellationToken cancellationToken)
    {
        EvaluateWhenDue();
        return Task.CompletedTask;
    }

    private async Task EvaluateAsync(State held)
    {
        hasMoved = false;
        window.Start();
        try
        {
            var evaluation = await evaluator.EvaluateAsync(Current(held).Definition, deactivating.Token);
            deactivating.Token.ThrowIfCancellationRequested();
            await ApplyAsync(held, evaluation);
            window.End(evaluation.Debounce);
        }
        catch (OperationCanceledException) when (deactivating.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            LogEvaluationFailed(logger, exception, this.GetPrimaryKey());
            window.End();
        }

        EvaluateWhenDue();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Error evaluating helper {HelperId}.")]
    private static partial void LogEvaluationFailed(ILogger logger, Exception exception, Guid helperId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Helper {HelperId} not found; skipping its evaluation.")]
    private static partial void LogNotFound(ILogger logger, Guid helperId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Helper {HelperId} ends while its evaluation is still running.")]
    private static partial void LogEndedWhileBusy(ILogger logger, Guid helperId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The value of helper {HelperId} could not be stored before its grain ended.")]
    private static partial void LogEndsWithoutStore(ILogger logger, Exception exception, Guid helperId);

    private sealed class State(Guid id, ClaimedRow row, HelperRecord? known)
    {
        public HelperRecord? Known { get; private set; } = known;

        public HelperDefinition Definition { get; private set; } = new(
            id, row.Name, row.AttachedToLogicalDeviceId, row.Type, row.ResultType, row.ExpressionBody,
            row.EvaluationDebounceMs);

        public HelperType Type { get; } = row.Type;

        public string? ResultType { get; } = row.ResultType;

        public string ConfigJson { get; private set; } = row.ConfigJson;

        public long ClaimedVersion { get; } = row.Version;

        public long Version { get; set; } = row.Version;

        public string ValueJson { get; set; } = row.ValueJson;

        public DateTimeOffset UpdatedAtUtc { get; set; } = row.UpdatedAtUtc;

        public HelperEvaluationStatus Status { get; set; } = row.LastEvaluationStatus;

        public string? Detail { get; set; } = row.LastEvaluationDetail;

        public DateTimeOffset? StatusChangedAtUtc { get; set; } = row.LastEvaluationStatusChangedAtUtc;

        public void Adopt(HelperRecord record)
        {
            Known = record;
            Definition = Definition with
            {
                Name = record.Name,
                AttachedDeviceId = record.AttachedDeviceId,
                ExpressionBody = record.ExpressionBody,
                DebounceMs = record.DebounceMs,
            };
            ConfigJson = record.ConfigJson;
        }
    }

    private sealed record ClaimedRow(
        string Name,
        Guid? AttachedToLogicalDeviceId,
        string? ExpressionBody,
        int EvaluationDebounceMs,
        HelperType Type,
        string? ResultType,
        string ConfigJson,
        string ValueJson,
        DateTimeOffset UpdatedAtUtc,
        HelperEvaluationStatus LastEvaluationStatus,
        string? LastEvaluationDetail,
        DateTimeOffset? LastEvaluationStatusChangedAtUtc,
        long Version);
}
