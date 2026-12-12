using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Configuration;
using Reeve.Application.Helpers;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Helpers;

public sealed partial class HelperEvaluationWorker : BackgroundService
{
    private const string EvaluationErrorMessage = "Error evaluating helper {HelperId}.";

    private readonly IHelperEvaluationQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InfrastructureDeviceStateFeed _stateFeed;
    private readonly ISystemClock _clock;
    private readonly IConfigActionRunner _runner;
    private readonly HelperGraphView _graphView;
    private readonly IReplicaPhase _phase;
    private readonly IFeatureConfig<HomeConfig> _homeConfig;
    private readonly HelperEvaluationContextBuilder _contextBuilder;
    private readonly HelperTypedTreeCache _treeCache;
    private readonly ILogger<HelperEvaluationWorker> _logger;
    private readonly SemaphoreSlim _passSlots;
    private readonly int _maxParallel;

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastEvaluated = new();

    internal long TotalEvaluations => Interlocked.Read(ref _totalEvaluations);
    private long _totalEvaluations;

    internal long GetEvaluationsForHelper(Guid helperId)
        => _perHelperEvaluations.TryGetValue(helperId, out var count) ? count : 0L;

    private readonly ConcurrentDictionary<Guid, long> _perHelperEvaluations = new();

    internal Func<Guid, Task>? AfterEvaluationForTest { get; set; }

    internal volatile bool PauseForTest;

    private volatile TaskCompletionSource _resumeSignal = CreateSignalledSource();

    private static TaskCompletionSource CreateSignalledSource()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    public HelperEvaluationWorker(
        IHelperEvaluationQueue queue,
        IServiceScopeFactory scopeFactory,
        InfrastructureDeviceStateFeed stateFeed,
        ISystemClock clock,
        IOptions<HelpersOptions> helpersOptions,
        IConfigActionRunner runner,
        HelperGraphView graphView,
        IReplicaPhase phase,
        HelperTypedTreeCache treeCache,
        IFeatureConfig<HomeConfig> homeConfig,
        ILogger<HelperEvaluationWorker> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _stateFeed = stateFeed;
        _clock = clock;
        _runner = runner;
        _graphView = graphView;
        _phase = phase;
        _treeCache = treeCache;
        _homeConfig = homeConfig;
        _contextBuilder = new HelperEvaluationContextBuilder(clock, homeConfig);
        _logger = logger;
        _maxParallel = Math.Max(1, helpersOptions.Value.WorkerMaxParallel);
        _passSlots = new SemaphoreSlim(_maxParallel);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var maxParallel = _maxParallel;
        LogWorkerStarting(_logger, maxParallel);

        var tasks = Enumerable.Range(0, maxParallel)
            .Select(_ => RunWorkerLoopAsync(stoppingToken))
            .ToArray();

        try
        {
            await Task.WhenAll(tasks);
        }
        finally
        {
            await WhenTrailingIdleAsync();
        }
        _logger.LogInformation("HelperEvaluationWorker stopped.");
    }

    private async Task RunWorkerLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HelperEvaluationRequest request;
            try
            {
                request = await _queue.DequeueAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (PauseForTest)
            {
                await _resumeSignal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await EvaluateSerialisedAsync(request, cancellationToken);
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    _logger.LogError(ex, EvaluationErrorMessage, request.HelperId);
            }
        }
    }

    internal void SuspendForTest()
    {
        _resumeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PauseForTest = true;
    }

    internal void ResumeForTest()
    {
        PauseForTest = false;
        _resumeSignal.TrySetResult();
    }

    internal void ResetDebounceStateForTest()
    {
        _lastEvaluated.Clear();
    }

    [LoggerMessage(Level = LogLevel.Trace, Message = "Helper {HelperId} is part of a stored dependency cycle; skipping evaluation.")]
    private static partial void LogDependencyCycle(ILogger logger, Guid helperId);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Helper {HelperId} debounced (elapsed {Elapsed:F0}ms < debounce {Debounce}ms).")]
    private static partial void LogDebounced(ILogger logger, Guid helperId, double elapsed, int debounce);

    [LoggerMessage(Level = LogLevel.Information, Message = "HelperEvaluationWorker starting with {MaxParallel} worker(s).")]
    private static partial void LogWorkerStarting(ILogger logger, int maxParallel);

    private sealed class HelperRun
    {
        public HelperEvaluationRequest? Pending;
        public DateTimeOffset? NotBefore;
    }

    private readonly Dictionary<Guid, HelperRun> _runs = new();
    private readonly ConcurrentDictionary<Guid, Task> _trailing = new();

    internal Func<TimeSpan, CancellationToken, Task> DelayForTest { get; set; } = Task.Delay;

    internal async Task WhenTrailingIdleForTest()
        => await WhenTrailingIdleAsync();

    private async Task WhenTrailingIdleAsync()
    {
        while (true)
        {
            var open = _trailing.Values.ToArray();
            if (open.Length == 0)
                return;
            await Task.WhenAll(open);
        }
    }

    private Task EvaluateSerialisedAsync(HelperEvaluationRequest request, CancellationToken cancellationToken)
    {
        HelperRun run;
        lock (_runs)
        {
            if (_runs.TryGetValue(request.HelperId, out var existing))
            {
                existing.Pending = existing.NotBefore is { } notBefore && request.EnqueuedAtUtc < notBefore
                    ? request with { EnqueuedAtUtc = notBefore }
                    : request;
                return Task.CompletedTask;
            }

            run = _runs[request.HelperId] = new HelperRun();
        }

        return DriveAsync(run, request, bypassDebounce: false, rethrowLastFailure: true, cancellationToken);
    }

    private async Task DriveAsync(
        HelperRun run,
        HelperEvaluationRequest first,
        bool bypassDebounce,
        bool rethrowLastFailure,
        CancellationToken cancellationToken)
    {
        var helperId = first.HelperId;
        var current = first;
        var released = false;
        try
        {
            while (true)
            {
                Exception? failure = null;
                DebounceWait? wait = null;
                try
                {
                    await _passSlots.WaitAsync(cancellationToken);
                    try
                    {
                        wait = await ProcessRequestAsync(current, bypassDebounce, cancellationToken);
                    }
                    finally
                    {
                        _passSlots.Release();
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    failure = ex;
                }

                bypassDebounce = false;

                var next = SettlePass(run, helperId, current, wait, ref released);

                if (wait is { } scheduled)
                {
                    ScheduleTrailingPass(run, helperId, scheduled.Delay, cancellationToken);
                    return;
                }

                if (next is null)
                {
                    SettleFailure(failure, helperId, rethrowLastFailure);
                    return;
                }

                SettleFailure(failure, helperId, false);
                current = next;
            }
        }
        finally
        {
            if (!released)
            {
                lock (_runs)
                    _runs.Remove(helperId);
            }
        }
    }

    private void SettleFailure(Exception? failure, Guid helperId, bool rethrow)
    {
        if (failure is null)
            return;
        if (rethrow)
            ExceptionDispatchInfo.Capture(failure).Throw();
        _logger.LogError(failure, EvaluationErrorMessage, helperId);
    }

    private HelperEvaluationRequest? SettlePass(
        HelperRun run, Guid helperId, HelperEvaluationRequest current, DebounceWait? wait, ref bool released)
    {
        HelperEvaluationRequest? next;
        lock (_runs)
        {
            next = run.Pending;
            if (wait is { } debounced)
            {
                var newest = next ?? current;
                run.NotBefore = debounced.WindowEnd;
                run.Pending = newest with
                {
                    EnqueuedAtUtc = newest.EnqueuedAtUtc > debounced.WindowEnd ? newest.EnqueuedAtUtc : debounced.WindowEnd,
                };
                released = true;
            }
            else if (next is null)
            {
                _runs.Remove(helperId);
                released = true;
            }
            else
            {
                run.Pending = null;
            }
        }

        return next;
    }

    private void ScheduleTrailingPass(HelperRun run, Guid helperId, TimeSpan delay, CancellationToken cancellationToken)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await DelayForTest(delay, cancellationToken);
            }
            catch (Exception)
            {
                lock (_runs)
                    _runs.Remove(helperId);
                return;
            }

            HelperEvaluationRequest pending;
            lock (_runs)
            {
                pending = run.Pending!;
                run.Pending = null;
                run.NotBefore = null;
            }

            try
            {
                await DriveAsync(run, pending, bypassDebounce: true, rethrowLastFailure: false, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, EvaluationErrorMessage, helperId);
            }
        }, CancellationToken.None);
        _trailing[helperId] = task;
        _ = task.ContinueWith(
            _ => ((ICollection<KeyValuePair<Guid, Task>>)_trailing).Remove(new(helperId, task)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private readonly record struct DebounceWait(TimeSpan Delay, DateTimeOffset WindowEnd);

    private async Task<DebounceWait?> ProcessRequestAsync(
        HelperEvaluationRequest request, bool bypassDebounce, CancellationToken cancellationToken)
    {
        DebounceWait? result = null;
        var ran = await _runner.TryRunAsync(async token =>
        {
            if (_phase.Current != ReplicaPhase.Serving)
                return;
            result = await ProcessRequestInActionAsync(request, bypassDebounce, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return ran ? result : null;
    }

    private async Task<DebounceWait?> ProcessRequestInActionAsync(
        HelperEvaluationRequest request, bool bypassDebounce, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var helper = await dbContext.Helpers
            .AsNoTracking()
            .SingleOrDefaultAsync(h => h.Id == request.HelperId, cancellationToken);

        if (helper == null)
        {
            _logger.LogWarning("HelperEvaluationWorker: helper {HelperId} not found; skipping.", request.HelperId);
            _treeCache.Remove(request.HelperId);
            return null;
        }

        if (!IsEvaluable(helper))
        {
            _treeCache.Remove(helper.Id);
            return null;
        }

        if (_graphView.TryGet() is { } graph && graph.IsCycleMember(helper.Id))
        {
            LogDependencyCycle(_logger, helper.Id);
            return null;
        }

        if (DebounceWaitFor(helper, request, bypassDebounce) is { } debounceWait)
            return debounceWait;

        _lastEvaluated.AddOrUpdate(helper.Id, request.EnqueuedAtUtc,
            (_, prev) => request.EnqueuedAtUtc > prev ? request.EnqueuedAtUtc : prev);

        await using var transaction = HelperDependencyGraph.IsRelational(dbContext)
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (transaction is not null)
        {
            await dbContext.Database.AdvisoryXactLockAsync(
                AdvisoryLockKey.FromHashedText(request.HelperId.ToString("N")), cancellationToken: cancellationToken);
        }

        var change = await EvaluateAndPersistAsync(scope, dbContext, request, cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        if (change is { } persisted)
            await EmitChangeAsync(persisted.Entity, persisted.Previous, persisted.Current, cancellationToken);
        return null;
    }

    private DebounceWait? DebounceWaitFor(Helper helper, HelperEvaluationRequest request, bool bypassDebounce)
    {
        var debounceMs = helper.EvaluationDebounceMs;
        if (debounceMs > 0 && !bypassDebounce)
        {
            var now = request.EnqueuedAtUtc;
            if (_lastEvaluated.TryGetValue(helper.Id, out var lastEval))
            {
                var elapsed = (now - lastEval).TotalMilliseconds;
                if (elapsed < debounceMs)
                {
                    LogDebounced(_logger, helper.Id, elapsed, debounceMs);
                    var windowEnd = lastEval.AddMilliseconds(debounceMs);
                    var remaining = Math.Max(0, (windowEnd - _clock.UtcNow).TotalMilliseconds);
                    return new DebounceWait(TimeSpan.FromMilliseconds(Math.Min(debounceMs, remaining)), windowEnd);
                }
            }
        }

        return null;
    }

    private bool IsEvaluable(Helper helper)
    {
        if (helper.Type != HelperType.ExpressionDerived)
            return false;

        if (string.IsNullOrWhiteSpace(helper.ExpressionBody))
        {
            _logger.LogWarning("HelperEvaluationWorker: helper {HelperId} has no expression body; skipping.", helper.Id);
            return false;
        }

        return true;
    }

    private readonly record struct PersistedChange(Helper Entity, string Previous, string Current);

    private async Task<PersistedChange?> EvaluateAndPersistAsync(
        IServiceScope scope,
        ReeveDbContext dbContext,
        HelperEvaluationRequest request,
        CancellationToken cancellationToken)
    {
        var helper = await dbContext.Helpers
            .SingleOrDefaultAsync(h => h.Id == request.HelperId, cancellationToken);
        if (helper == null || !IsEvaluable(helper))
        {
            _treeCache.Remove(request.HelperId);
            return null;
        }

        Interlocked.Increment(ref _totalEvaluations);
        _perHelperEvaluations.AddOrUpdate(helper.Id, 1L, (_, old) => old + 1L);

        if (!HelperResultTypes.TryParse(helper.ResultType, out var declared))
        {
            const string noType = "The helper declares no valid result type, so its expression is not evaluated.";
            _logger.LogWarning("Helper {HelperId}: {Reason}", helper.Id, noType);
            await RecordOutcomeAsync(dbContext, helper.Id, HelperEvaluationStatus.EvaluationError, noType, cancellationToken);
            return null;
        }

        var helperResolver = scope.ServiceProvider.GetService<IHelperResolver>();

        var depKeys = ExpressionDependencyWalker.Instance.DependenciesFromSource(helper.ExpressionBody!);
        var referencedDeviceNames = HelperDependencyKeys.DeviceNames(depKeys);

        var expressionScope = await _contextBuilder
            .BuildAsync(dbContext, helperResolver, referencedDeviceNames, helper.ExpressionBody!, cancellationToken);

        var inputs = new HelperTypingInputs(helper.ExpressionBody!, helper.ResultType!, expressionScope.TypingSignature);
        var tree = _treeCache.TryGet(helper.Id, inputs);
        if (tree is null)
        {
            tree = await TypeAndCacheTreeAsync(dbContext, helper, declared, expressionScope, depKeys, inputs, cancellationToken);
            if (tree is null)
                return null;
        }

        object? result;
        try
        {
            result = TypedExpressionEvaluator.Evaluate(tree, await expressionScope.EvaluationAsync(tree, cancellationToken));
        }
        catch (ExpressionEvaluationException ex)
        {
            _logger.LogWarning(ex, "Helper {HelperId}: expression evaluation error.", helper.Id);
            var status = ex.Category == "value-absent"
                ? HelperEvaluationStatus.UnresolvedReference
                : HelperEvaluationStatus.EvaluationError;
            await RecordOutcomeAsync(dbContext, helper.Id, status, ex.Message, cancellationToken);
            return null;
        }

        var newValueJson = HelperJsonText.Write(result);

        if (AfterEvaluationForTest is { } afterEvaluation)
            await afterEvaluation(helper.Id);

        var evalTime = _clock.UtcNow;

        var tracked = helper;
        await dbContext.Entry(tracked).ReloadAsync(cancellationToken);
        if (dbContext.Entry(tracked).State == EntityState.Detached) return null;

        var statusMoved = tracked.RecordEvaluationOutcome(HelperEvaluationStatus.Ok, null, evalTime);

        if (tracked.ValueJson == newValueJson)
        {
            if (statusMoved)
                await dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }

        var previousValue = tracked.ValueJson;
        tracked.SetValue(newValueJson, evalTime);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new PersistedChange(tracked, previousValue, newValueJson);
    }

    private async Task<TypedExpression?> TypeAndCacheTreeAsync(
        ReeveDbContext dbContext,
        Helper helper,
        PortTerm declared,
        HelperExpressionScope expressionScope,
        IReadOnlySet<string> depKeys,
        HelperTypingInputs inputs,
        CancellationToken cancellationToken)
    {
        _treeCache.Remove(helper.Id);
        var typed = ExpressionTyper.Type(helper.ExpressionBody!, expressionScope.Typing);
        if (typed.Tree is null)
        {
            var refusal = typed.Refusal;
            var status = refusal?.RuleId switch
            {
                ReeveWorkflow.Core.Compilation.CompilationRules.ExpressionSyntax => HelperEvaluationStatus.SyntaxError,
                ReeveWorkflow.Core.Compilation.CompilationRules.ExpressionUnknownNamespace => HelperEvaluationStatus.UnresolvedReference,
                _ => HelperEvaluationStatus.EvaluationError,
            };
            _logger.LogWarning("Helper {HelperId}: expression refused: {Reason}", helper.Id, refusal?.Message);
            await RecordOutcomeAsync(dbContext, helper.Id, status, refusal?.Message, cancellationToken);
            return null;
        }

        if (!HelperResultTypes.Admits(declared, typed.Tree.Term))
        {
            var mismatch = HelperResultTypes.Mismatch(declared, typed.Tree.Term);
            _logger.LogWarning("Helper {HelperId}: {Reason}", helper.Id, mismatch);
            await RecordOutcomeAsync(dbContext, helper.Id, HelperEvaluationStatus.EvaluationError, mismatch, cancellationToken);
            return null;
        }

        var tree = typed.Tree;
        if (!depKeys.Any(key => key.StartsWith("helper:", StringComparison.Ordinal)))
            _treeCache.Store(helper.Id, inputs, tree);

        return tree;
    }

    internal Task ProcessRequestForTestAsync(HelperEvaluationRequest request, CancellationToken cancellationToken)
        => EvaluateSerialisedAsync(request, cancellationToken);

    private Task EmitChangeAsync(Helper entity, string previousValue, string newValue, CancellationToken cancellationToken)
        => HelperEventState.EmitChangeAsync(
            _stateFeed,
            entity.Id,
            entity.Name,
            entity.AttachedToLogicalDeviceId,
            previousValue,
            newValue,
            _clock.UtcNow,
            cancellationToken);

    internal Task<HelperExpressionScope> BuildExpressionContextForTestAsync(
        ReeveDbContext db,
        IHelperResolver? resolver,
        IReadOnlySet<string> referencedDeviceNames,
        string expressionBody,
        CancellationToken cancellationToken)
        => new HelperEvaluationContextBuilder(_clock, _homeConfig)
            .BuildAsync(db, resolver, referencedDeviceNames, expressionBody, cancellationToken);

    private async Task RecordOutcomeAsync(
        ReeveDbContext dbContext,
        Guid helperId,
        HelperEvaluationStatus status,
        string? detail,
        CancellationToken cancellationToken)
    {
        try
        {
            var tracked = await dbContext.Helpers
                .SingleOrDefaultAsync(h => h.Id == helperId, cancellationToken);
            if (tracked == null)
                return;

            if (tracked.RecordEvaluationOutcome(status, detail, _clock.UtcNow))
                await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Helper {HelperId}: could not record evaluation outcome.", helperId);
        }
        }
}
