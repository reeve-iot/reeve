using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Helpers;

internal sealed partial class HelperEvaluator : IHelperEvaluator
{
    private readonly IHelperEvaluationResolvers _resolvers;
    private readonly HelperGraphs _graphs;
    private readonly HelperEvaluationContextBuilder _contextBuilder;
    private readonly HelperTypedTreeCache _treeCache;
    private readonly ILogger<HelperEvaluator> _logger;
    private readonly SemaphoreSlim _passSlots;

    public HelperEvaluator(
        IHelperEvaluationResolvers resolvers,
        IOptions<HelpersOptions> helpersOptions,
        HelperGraphs graphs,
        HelperTypedTreeCache treeCache,
        HelperEvaluationContextBuilder contextBuilder,
        ILogger<HelperEvaluator> logger)
    {
        _resolvers = resolvers;
        _graphs = graphs;
        _treeCache = treeCache;
        _contextBuilder = contextBuilder;
        _logger = logger;
        _passSlots = new SemaphoreSlim(Math.Max(1, helpersOptions.Value.WorkerMaxParallel));
    }

    public async Task<HelperEvaluation> EvaluateAsync(HelperDefinition helper, CancellationToken cancellationToken)
    {
        await _passSlots.WaitAsync(cancellationToken);
        try
        {
            return await EvaluateInSlotAsync(helper, cancellationToken);
        }
        finally
        {
            _passSlots.Release();
        }
    }

    private async Task<HelperEvaluation> EvaluateInSlotAsync(HelperDefinition helper, CancellationToken cancellationToken)
    {
        if (!IsEvaluable(helper))
        {
            _treeCache.Remove(helper.Id);
            return new HelperEvaluation(TimeSpan.Zero);
        }

        if (_graphs.TryGet() is { } graph && graph.IsCycleMember(helper.Id))
        {
            LogDependencyCycle(_logger, helper.Id);
            return new HelperEvaluation(TimeSpan.Zero);
        }

        var outcome = await EvaluateExpressionAsync(helper, cancellationToken);
        return outcome with { Debounce = TimeSpan.FromMilliseconds(helper.DebounceMs) };
    }

    [LoggerMessage(Level = LogLevel.Trace, Message = "Helper {HelperId} is part of a stored dependency cycle; skipping evaluation.")]
    private static partial void LogDependencyCycle(ILogger logger, Guid helperId);

    private bool IsEvaluable(HelperDefinition helper)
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

    private async Task<HelperEvaluation> EvaluateExpressionAsync(HelperDefinition helper, CancellationToken cancellationToken)
    {
        if (!HelperResultTypes.TryParse(helper.ResultType, out var declared))
        {
            const string noType = "The helper declares no valid result type, so its expression is not evaluated.";
            _logger.LogWarning("Helper {HelperId}: {Reason}", helper.Id, noType);
            return Failed(HelperEvaluationStatus.EvaluationError, noType);
        }

        var depKeys = ExpressionDependencyWalker.Instance.DependenciesFromSource(helper.ExpressionBody!);
        var referencedDeviceNames = HelperDependencyKeys.DeviceNames(depKeys);

        var expressionScope = await _contextBuilder
            .BuildAsync(_resolvers.ForPass(), referencedDeviceNames, helper.ExpressionBody!, cancellationToken);
        var outcome = await EvaluateInScopeAsync(helper, declared, expressionScope, depKeys, cancellationToken);
        return outcome with { FreshDevices = expressionScope.FreshDevices };
    }

    private async Task<HelperEvaluation> EvaluateInScopeAsync(
        HelperDefinition helper, PortTerm declared, HelperExpressionScope expressionScope, IReadOnlySet<string> depKeys,
        CancellationToken cancellationToken)
    {
        var inputs = new HelperTypingInputs(helper.ExpressionBody!, helper.ResultType!, expressionScope.TypingSignature);
        var tree = _treeCache.TryGet(helper.Id, inputs);
        if (tree is null)
        {
            var (typed, failure) = TypeAndCacheTree(helper, declared, expressionScope, depKeys, inputs);
            if (failure is not null)
                return failure;
            tree = typed!;
        }

        try
        {
            var result = TypedExpressionEvaluator.Evaluate(tree, await expressionScope.EvaluationAsync(tree, cancellationToken));
            return new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, null, HelperJsonText.Write(result));
        }
        catch (ExpressionEvaluationException ex)
        {
            _logger.LogWarning(ex, "Helper {HelperId}: expression evaluation error.", helper.Id);
            var status = ex.Category == "value-absent"
                ? HelperEvaluationStatus.UnresolvedReference
                : HelperEvaluationStatus.EvaluationError;
            return Failed(status, ex.Message);
        }
    }

    private static HelperEvaluation Failed(HelperEvaluationStatus status, string? detail) =>
        new(TimeSpan.Zero, status, detail);

    private (TypedExpression? Tree, HelperEvaluation? Failure) TypeAndCacheTree(
        HelperDefinition helper,
        PortTerm declared,
        HelperExpressionScope expressionScope,
        IReadOnlySet<string> depKeys,
        HelperTypingInputs inputs)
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
            return (null, Failed(status, refusal?.Message));
        }

        if (!HelperResultTypes.Admits(declared, typed.Tree.Term))
        {
            var mismatch = HelperResultTypes.Mismatch(declared, typed.Tree.Term);
            _logger.LogWarning("Helper {HelperId}: {Reason}", helper.Id, mismatch);
            return (null, Failed(HelperEvaluationStatus.EvaluationError, mismatch));
        }

        var tree = typed.Tree;
        if (!depKeys.Any(key => key.StartsWith("helper:", StringComparison.Ordinal)))
            _treeCache.Store(helper.Id, inputs, tree);

        return (tree, null);
    }
}
