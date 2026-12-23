using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperExpressionScope
{
    private readonly Func<TypedExpression, CancellationToken, Task<ExpressionEvaluationScope>> evaluation;

    internal HelperExpressionScope(
        ExpressionTypingScope typing, string typingSignature,
        Func<TypedExpression, CancellationToken, Task<ExpressionEvaluationScope>> evaluation)
    {
        Typing = typing;
        TypingSignature = typingSignature;
        this.evaluation = evaluation;
    }

    public ExpressionTypingScope Typing { get; }

    public string TypingSignature { get; }

    public Task<ExpressionEvaluationScope> EvaluationAsync(TypedExpression tree, CancellationToken cancellationToken) =>
        evaluation(tree, cancellationToken);
}

public sealed class HelperEvaluationContextBuilder(ISystemClock clock, IFeatureConfig<HomeConfig> homeConfig)
{
    public async Task<HelperExpressionScope> BuildAsync(
        ReeveDbContext dbContext,
        IHelperResolver? helperResolver,
        IReadOnlySet<string> referencedDeviceNames,
        string expressionBody,
        CancellationToken cancellationToken)
    {
        List<LogicalDevice> devices;
        if (referencedDeviceNames.Count == 0)
        {
            devices = [];
        }
        else
        {
            devices = await dbContext.LogicalDevices
                .AsNoTracking()
                .Where(d => referencedDeviceNames.Contains(d.FriendlyName) && d.RetiredAtUtc == null)
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .ToListAsync(cancellationToken);
        }

        var utcNow = clock.UtcNow;
        var localNow = TimeZoneInfo.ConvertTime(utcNow, ResolveHomeTimeZone());
        var readings = HelperDeviceReading.ByLiveName(devices);

        var resolver = helperResolver ?? NullHelperResolver.Instance;
        var device = HelperDeviceNamespaces.Device(readings);
        var raw = HelperDeviceNamespaces.Raw(readings);
        var paths = HelperPathsIn(expressionBody);
        var answers = paths.Count == 0
            ? new Dictionary<HelperPath, NamespacePathCheckAnswer>()
            : await resolver.CheckAsync(paths, cancellationToken).ConfigureAwait(false);
        var typing = TypingScope(answers, readings);
        return new HelperExpressionScope(typing, TypingSignature(readings), async (tree, token) =>
        {
            var values = tree.HelperPaths.Count == 0
                ? new Dictionary<HelperPath, object?>()
                : await resolver.ReadAsync(tree.HelperPaths, token).ConfigureAwait(false);
            return new ExpressionEvaluationScope.Builder()
                .Now(utcNow, localNow)
                .Helper(values)
                .Namespace(device)
                .Namespace(raw)
                .Build();
        });
    }

    internal static IReadOnlyCollection<HelperPath> HelperPathsIn(string expressionBody)
    {
        var paths = new HashSet<HelperPath>();
        try
        {
            foreach (var token in new ExpressionLexer(expressionBody).Tokenize().Where(token => token.Kind == TokenKind.Variable))
            {
                if (ExpressionPath.TrySplit(token.Text, ExpressionKeyShapes.Library, out var parts, out _) && parts.Namespace == "helper")
                    paths.Add(new HelperPath(parts.Key));
            }
        }
        catch (ExpressionSyntaxException)
        {
        }

        return paths;
    }

    internal static string TypingSignature(IReadOnlyDictionary<string, HelperDeviceReading> readings) =>
        string.Join('\u0001', readings
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + '\u0000' + string.Join(',', pair.Value.DeclaredKeys.Order(StringComparer.Ordinal))));

    internal static ExpressionTypingScope TypingScope(
        IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer> answers, IReadOnlyDictionary<string, HelperDeviceReading> readings) =>
        new ExpressionTypingScope.Builder()
            .Helper(answers)
            .Namespace(HelperDeviceNamespaces.Device(readings))
            .Namespace(HelperDeviceNamespaces.Raw(readings))
            .Build();

    private TimeZoneInfo ResolveHomeTimeZone()
    {
        var timeZoneId = (homeConfig.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.Home))).TimeZoneId;
        if (string.IsNullOrWhiteSpace(timeZoneId))
            return TimeZoneInfo.Utc;

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }
}
