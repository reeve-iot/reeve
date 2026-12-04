using System.Collections;
using System.Globalization;
using System.Text.Json;
using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolProbeBlockFactory() : PoolExecutionBlockFactory(Id)
{
    public const string Id = "pool-fixture.probe";

    public override IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Text", "Text", PortValueType.String, false),
        new("Number", "Number", PortValueType.Number, false),
        new("Count", "Count", PortValueType.Int, false),
        new("Flag", "Flag", PortValueType.Boolean, false),
        new("When", "When", PortValueType.DateTime, false),
        new("MaybeCount", "Maybe count", PortValueType.Of("Int?"), false),
        new("MaybeText", "Maybe text", PortValueType.Of("String?"), false),
        new("Counts", "Counts", PortValueType.Of("Collection<Int?>"), false),
        new("Lookup", "Lookup", PortValueType.Of("Map<String,Collection<String>>"), false),
        new("Target", "Target", PortValueType.Of("Device"), false),
        new("Targets", "Targets", PortValueType.Of("Collection<Device>"), false),
        new("Scores", "Scores", PortValueType.Of("Map<String,Number>"), false),
        new("Instants", "Instants", PortValueType.Of("Collection<DateTime>"), false),
    ];

    public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Report", "Report", PortValueType.Of("Map<String,String>"), false),
        new("Values", "Values", PortValueType.Of("Map<String,String>"), false),
    ];

    public override IWorkflowBlockPlugin Create() => new PoolProbeBlock();
}

public sealed class PoolProbeBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var report = new Dictionary<string, string>();
        var values = new Dictionary<string, string>();
        foreach (var (key, value) in inputs)
        {
            report[key] = value is null ? "null" : value.GetType().ToString();
            values[key] = Format(value);
        }

        return Task.FromResult<IReadOnlyDictionary<string, object?>>(
            new Dictionary<string, object?> { ["Report"] = report, ["Values"] = values });
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        string text => text,
        DateTimeOffset instant => instant.ToString("O", CultureInfo.InvariantCulture),
        JsonElement element => element.GetRawText(),
        IDictionary dictionary => "{" + string.Join(",", dictionary.Keys.Cast<object>().Select(key => $"{key}:{Format(dictionary[key])}")) + "}",
        IEnumerable sequence => "[" + string.Join(",", sequence.Cast<object?>().Select(Format)) + "]",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
