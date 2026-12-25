using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Configuration;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Helpers;

internal sealed partial class HelperEvaluator : IHelperEvaluator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InfrastructureDeviceStateFeed _stateFeed;
    private readonly ISystemClock _clock;
    private readonly HelperGraphs _graphs;
    private readonly HelperEvaluationContextBuilder _contextBuilder;
    private readonly HelperTypedTreeCache _treeCache;
    private readonly ILogger<HelperEvaluator> _logger;
    private readonly SemaphoreSlim _passSlots;

    public HelperEvaluator(
        IServiceScopeFactory scopeFactory,
        InfrastructureDeviceStateFeed stateFeed,
        ISystemClock clock,
        IOptions<HelpersOptions> helpersOptions,
        HelperGraphs graphs,
        HelperTypedTreeCache treeCache,
        IFeatureConfig<HomeConfig> homeConfig,
        ILogger<HelperEvaluator> logger)
    {
        _scopeFactory = scopeFactory;
        _stateFeed = stateFeed;
        _clock = clock;
        _graphs = graphs;
        _treeCache = treeCache;
        _contextBuilder = new HelperEvaluationContextBuilder(clock, homeConfig);
        _logger = logger;
        _passSlots = new SemaphoreSlim(Math.Max(1, helpersOptions.Value.WorkerMaxParallel));
    }

    public async Task<TimeSpan> EvaluateAsync(Guid helperId, CancellationToken cancellationToken)
    {
        await _passSlots.WaitAsync(cancellationToken);
        try
        {
            return await EvaluateInSlotAsync(helperId, cancellationToken);
        }
        finally
        {
            _passSlots.Release();
        }
    }

    private async Task<TimeSpan> EvaluateInSlotAsync(Guid helperId, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var helper = await dbContext.Helpers.SingleOrDefaultAsync(h => h.Id == helperId, cancellationToken);
        if (helper == null)
            _logger.LogWarning("Helper {HelperId} not found; skipping its evaluation.", helperId);

        if (helper == null || !IsEvaluable(helper))
        {
            _treeCache.Remove(helperId);
            return TimeSpan.Zero;
        }

        if (_graphs.TryGet() is { } graph && graph.IsCycleMember(helper.Id))
        {
            LogDependencyCycle(_logger, helper.Id);
            return TimeSpan.Zero;
        }

        if (await EvaluateAndPersistAsync(scope, dbContext, helper, cancellationToken) is { } persisted)
            await EmitChangeAsync(persisted.Entity, persisted.Previous, persisted.Current, cancellationToken);
        return TimeSpan.FromMilliseconds(helper.EvaluationDebounceMs);
    }

    [LoggerMessage(Level = LogLevel.Trace, Message = "Helper {HelperId} is part of a stored dependency cycle; skipping evaluation.")]
    private static partial void LogDependencyCycle(ILogger logger, Guid helperId);

    private bool IsEvaluable(Helper helper)
    {
        if (helper.Type != HelperType.ExpressionDerived)
            return false;

        if (string.IsNullOrWhiteSpace(helper.ExpressionBody))
        {
            _logger.LogWarning("Helper {HelperId} has no expression body; skipping its evaluation.", helper.Id);
            return false;
        }

        return true;
    }

    private readonly record struct PersistedChange(Helper Entity, string Previous, string Current);

    private async Task<PersistedChange?> EvaluateAndPersistAsync(
        IServiceScope scope,
        ReeveDbContext dbContext,
        Helper helper,
        CancellationToken cancellationToken)
    {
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

        var evalTime = _clock.UtcNow;

        await dbContext.Entry(helper).ReloadAsync(cancellationToken);
        if (dbContext.Entry(helper).State == EntityState.Detached) return null;

        var statusMoved = helper.RecordEvaluationOutcome(HelperEvaluationStatus.Ok, null, evalTime);

        if (helper.ValueJson == newValueJson)
        {
            if (statusMoved)
                await dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }

        var previousValue = helper.ValueJson;
        helper.SetValue(newValueJson, evalTime);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new PersistedChange(helper, previousValue, newValueJson);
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
