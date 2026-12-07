using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginPackaging.Tests.Declarations;

internal static class DeclarationSamples
{
    public const string DisplayName = "Demo plugin display name";

    public static PluginDeclaration Full() =>
        new(1, Factory(), new PluginPartsDescriptor(
            [
                Block("demo.alpha", inputs: [Port("In", "Number"), Port("Other", "Text")], outputs: [Port("Out", "Number")]),
                Block("demo.beta", inputs: [Port("Value", "Collection<$T>"), Port("Second", "Boolean")], outputs: [Port("Result", "Text")]),
            ],
            [Trigger("demo.trigger")],
            [new AlertSubscriberDescriptor("Demo.Subscriber")]));

    public static PluginFactoryDescriptor Factory(
        IReadOnlyList<PluginConfigField>? schema = null,
        IReadOnlyList<PluginDiscoveryMatcher>? matchers = null,
        IReadOnlyList<string>? permissions = null,
        IReadOnlyList<string>? deviceTypes = null,
        IReadOnlyList<string>? hosts = null) =>
        new(
            DisplayName,
            "A demo plugin",
            PluginCategory.InputOutput,
            schema ??
            [
                new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, "localhost", "The host"),
                new PluginConfigField("mode", "Mode", PluginConfigFieldType.Select, false, false, "a", null)
                {
                    Options = [new PluginConfigFieldOption("a", "Alpha"), new PluginConfigFieldOption("b", "Beta")],
                },
            ],
            matchers ??
            [
                new PluginDiscoveryMatcher(
                    "mdns",
                    new Dictionary<string, string> { ["service"] = "_demo._tcp", ["domain"] = "local" },
                    new Dictionary<string, string> { ["host"] = "demo", ["port"] = "80" }),
            ],
            permissions ?? ["network"],
            deviceTypes ?? ["Light"],
            hosts ?? ["example.org"],
            true);

    public static BlockPortDescriptor Port(string name = "Value", string type = "Number") =>
        new(name, name, type, true, null, [], false);

    public static BlockTypeDescriptor Block(
        string id = "demo.block",
        IReadOnlyList<BlockPortDescriptor>? inputs = null,
        IReadOnlyList<BlockPortDescriptor>? outputs = null,
        IReadOnlyList<BlockConfigFieldDescriptor>? configuration = null,
        IReadOnlyList<BlockTypeParameterDescriptor>? typeParameters = null,
        IReadOnlyList<BlockSubCanvasDescriptor>? subCanvases = null,
        string description = "A block") =>
        new(
            id, "Block", description, "Demo",
            inputs ?? [], outputs ?? [], configuration ?? [],
            true, false, null, false, false, false,
            typeParameters ?? [], subCanvases ?? [],
            false, false, false, null);

    public static TriggerTypeDescriptor Trigger(
        string id = "demo.trigger",
        IReadOnlyList<PluginConfigField>? schema = null,
        IReadOnlyList<TriggerPayloadFieldDescriptor>? payload = null) =>
        new(id, "Trigger", "A trigger", schema ?? [], payload ?? []);

    public static PluginDeclaration Of(
        PluginFactoryDescriptor? factory,
        IReadOnlyList<BlockTypeDescriptor>? blocks = null,
        IReadOnlyList<TriggerTypeDescriptor>? triggers = null,
        IReadOnlyList<AlertSubscriberDescriptor>? subscribers = null) =>
        new(1, factory, new PluginPartsDescriptor(blocks ?? [], triggers ?? [], subscribers ?? []));

    public static List<T> Many<T>(int count, Func<int, T> make) => Enumerable.Range(0, count).Select(make).ToList();
}
