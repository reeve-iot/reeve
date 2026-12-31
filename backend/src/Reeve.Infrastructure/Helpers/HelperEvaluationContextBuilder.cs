using System.Text.Json;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperExpressionScope
{
    private readonly Func<TypedExpression, CancellationToken, Task<ExpressionEvaluationScope>> evaluation;

    internal HelperExpressionScope(
        ExpressionTypingScope typing, string typingSignature, IReadOnlySet<Guid> freshDevices,
        Func<TypedExpression, CancellationToken, Task<ExpressionEvaluationScope>> evaluation)
    {
        Typing = typing;
        TypingSignature = typingSignature;
        FreshDevices = freshDevices;
        this.evaluation = evaluation;
    }

    public ExpressionTypingScope Typing { get; }

    public string TypingSignature { get; }

    public IReadOnlySet<Guid> FreshDevices { get; }

    public Task<ExpressionEvaluationScope> EvaluationAsync(TypedExpression tree, CancellationToken cancellationToken) =>
        evaluation(tree, cancellationToken);
}

public sealed class HelperEvaluationContextBuilder(
    ISystemClock clock,
    IFeatureConfig<HomeConfig> homeConfig,
    IConfigView<DeviceState> devices,
    DeviceIngestViewCache ingestViews,
    ILiveDeviceStates liveStates,
    IOptions<AutomationFreshnessOptions> freshness,
    IOptions<TelemetryIngestOptions> telemetryIngest)
{
    public async Task<HelperExpressionScope> BuildAsync(
        IHelperResolver? helperResolver,
        IReadOnlySet<string> referencedDeviceNames,
        string expressionBody,
        CancellationToken cancellationToken)
    {
        var (readings, freshDevices) = await ReadDevicesAsync(referencedDeviceNames, cancellationToken);
        var utcNow = clock.UtcNow;
        var localNow = TimeZoneInfo.ConvertTime(utcNow, ResolveHomeTimeZone());

        var resolver = helperResolver ?? NullHelperResolver.Instance;
        var device = HelperDeviceNamespaces.Device(readings);
        var raw = HelperDeviceNamespaces.Raw(readings);
        var paths = HelperPathsIn(expressionBody);
        var answers = paths.Count == 0
            ? new Dictionary<HelperPath, NamespacePathCheckAnswer>()
            : await resolver.CheckAsync(paths, cancellationToken).ConfigureAwait(false);
        var typing = TypingScope(answers, readings);
        return new HelperExpressionScope(typing, TypingSignature(readings), freshDevices, async (tree, token) =>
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

    private async Task<(IReadOnlyDictionary<string, HelperDeviceReading> Readings, IReadOnlySet<Guid> Fresh)> ReadDevicesAsync(
        IReadOnlySet<string> names, CancellationToken cancellationToken)
    {
        var readings = new Dictionary<string, HelperDeviceReading>(StringComparer.Ordinal);
        var fresh = new HashSet<Guid>();
        if (names.Count == 0)
        {
            return (readings, fresh);
        }

        var state = devices.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.Devices));
        var ids = names.Select(HelperIdSegment.Of).OfType<Guid>().ToHashSet();
        var lookup = new HelperNameLookup(
            state.Devices.Values
                .Where(record => record.RetiredAtUtc is null && (names.Contains(record.FriendlyName) || ids.Contains(record.Id)))
                .Select(record => (record.Id, record.FriendlyName)),
            []);
        var named = new List<(string Name, DeviceIngestView View)>();
        foreach (var name in names)
        {
            if (lookup.Find(new HelperReference.Device(name)) is HelperTarget.Found found
                && await ingestViews.GetAsync(found.Id, cancellationToken) is { } view)
            {
                named.Add((name, view));
            }
        }

        var held = await liveStates.ReadAsync(
            [.. named.Select(device => device.View).DistinctBy(view => view.Id)
                .Select(view => new AskedDevice(view.Id, [.. view.Sources.Select(source => source.Id)]))],
            cancellationToken);
        foreach (var (name, view) in named)
        {
            var active = held[view.Id].Sources.FirstOrDefault(source => source.SourceId == view.ActiveSourceId);
            readings[name] = ReadingOf(view, active);
            if (active is not null && !IsStale(active))
            {
                fresh.Add(view.Id);
            }
        }

        return (readings, fresh);
    }

    private bool IsStale(HeldSourceState held) => StateFreshnessGate.IsStale(
        held.ValueAtUtc, held.CapturedAtUtc, clock, freshness.Value.StaleTtl, telemetryIngest.Value.SourceTimeWindow, out _);

    private static HelperDeviceReading ReadingOf(DeviceIngestView view, HeldSourceState? active)
    {
        using var typedState = active?.TypedStateJson is { } typed ? JsonDocument.Parse(typed) : null;
        using var rawPayload = active?.RawPayloadJson is { } raw ? JsonDocument.Parse(raw) : null;

        return HelperDeviceReading.From(
            view.Sources.Select(source => source.Descriptor),
            CanonicalDeviceStateReader.ReadTypedState(typedState, view.ActiveDescriptor),
            view.ActiveDescriptor,
            rawPayload?.RootElement.Clone());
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
