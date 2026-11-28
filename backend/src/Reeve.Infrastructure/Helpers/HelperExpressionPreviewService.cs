using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperExpressionPreviewService : IHelperExpressionPreviewService
{
    private readonly ReeveDbContext db;
    private readonly IExpressionDependencyWalker dependencyWalker;
    private readonly IHelperResolver? helperResolver;
    private readonly HelperEvaluationContextBuilder contextBuilder;
    private readonly ILogger<HelperExpressionPreviewService> logger;

    public HelperExpressionPreviewService(
        ReeveDbContext db,
        ISystemClock clock,
        IFeatureConfig<HomeConfig> homeConfig,
        IExpressionDependencyWalker dependencyWalker,
        ILogger<HelperExpressionPreviewService> logger,
        IHelperResolver? helperResolver = null)
    {
        this.db = db;
        this.dependencyWalker = dependencyWalker;
        this.helperResolver = helperResolver;
        this.logger = logger;
        contextBuilder = new HelperEvaluationContextBuilder(clock, homeConfig);
    }

    public async Task<HelperExpressionPreviewResult> PreviewAsync(
        string expressionBody,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expressionBody))
            return new HelperExpressionPreviewResult(false, null, null, new("Expression is empty.", null, null));

        if (expressionBody.Length > ExpressionLimits.MaxExpressionLength)
        {
            return new HelperExpressionPreviewResult(false, null, null, new(
                $"Expression exceeds the maximum length of {ExpressionLimits.MaxExpressionLength} characters.",
                null, null));
        }

        var dependencies = dependencyWalker.DependenciesFromSource(expressionBody);
        var referencedDeviceNames = HelperDependencyKeys.DeviceNames(dependencies);

        var scope = await contextBuilder
            .BuildAsync(db, helperResolver, referencedDeviceNames, expressionBody, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var typed = ExpressionTyper.Type(expressionBody, scope.Typing);
            if (typed.Tree is null)
            {
                var refusal = typed.Refusal;
                return new HelperExpressionPreviewResult(false, null, null, new(
                    refusal?.Message ?? "The expression does not type.", refusal?.Position, null));
            }

            var result = TypedExpressionEvaluator.Evaluate(typed.Tree, await scope.EvaluationAsync(typed.Tree, cancellationToken).ConfigureAwait(false));
            return new HelperExpressionPreviewResult(true, result, typed.Tree.Term.ToString(), null);
        }
        catch (ExpressionEvaluationException ex)
        {
            return new HelperExpressionPreviewResult(false, null, null, new(ex.Message, ex.Position, ex.Suggestion));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Helper expression preview failed unexpectedly.");
            return new HelperExpressionPreviewResult(false, null, null, new(
                "The preview could not be computed.", null, null));
        }
    }
}
