using System.Text.Json;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed unsafe class PluginTable
{
    private readonly ReevePlugin plugin;

    private PluginTable(ReevePlugin plugin, string pluginTypeId, IReadOnlyList<string> operations, NativePluginFacts facts, IReadOnlyList<string> repairFlowIds)
    {
        this.plugin = plugin;
        PluginTypeId = pluginTypeId;
        Operations = operations;
        Facts = facts;
        RepairFlowIds = repairFlowIds;
    }

    public string PluginTypeId { get; }

    public IReadOnlyList<string> Operations { get; }

    public NativePluginFacts Facts { get; }

    public IReadOnlyList<string> RepairFlowIds { get; }

    public static PluginTable Read(ReevePlugin* plugin)
    {
        if (plugin == null)
        {
            throw LibraryException.Argument("The plugin is NULL.");
        }

        if (plugin->StructSize < sizeof(ReevePlugin))
        {
            throw LibraryException.Argument($"struct_size is {plugin->StructSize}; a reeve_plugin has {sizeof(ReevePlugin)} bytes.");
        }

        var table = *plugin;
        if (table.Create == null || table.Start == null || table.Stop == null || table.Destroy == null || table.Call == null)
        {
            throw LibraryException.Argument("A function of the reeve_plugin is NULL.");
        }

        var json = Utf8.ReadOptional(table.FactsJson, "facts_json") ?? "{}";
        var facts = LibraryException.Reading("facts_json", () => NativeJson.Read<NativePluginFacts>(json));
        var repairFlowIds = LibraryException.Reading("facts_json", () => ReadRepairFlowIds(json));
        return new PluginTable(table, Utf8.Read(table.PluginTypeId, "plugin_type_id"), Utf8.ReadList(table.Operations, "operations"), facts, repairFlowIds);
    }

    public (int Status, nint Instance) Create(NativeHost host, string config)
    {
        using var json = new Utf8(config);
        void* instance = null;
        var status = plugin.Create(plugin.User, host.Handle, json.Pointer, &instance);
        return (status, (nint)instance);
    }

    public void Start(nint instance, NativeReply reply) => plugin.Start((void*)instance, reply.Handle);

    public void Stop(nint instance, NativeReply reply) => plugin.Stop((void*)instance, reply.Handle);

    public void Destroy(nint instance) => plugin.Destroy((void*)instance);

    public void Call(nint instance, NativeHost host, string operation, string request, NativeReply reply)
    {
        using var name = new Utf8(operation);
        using var json = new Utf8(request);
        plugin.Call(plugin.User, (void*)instance, host.Handle, name.Pointer, json.Pointer, reply.Handle);
    }

    private static IReadOnlyList<string> ReadRepairFlowIds(string facts) =>
        JsonElement.Parse(facts).TryGetProperty("repairFlowIds", out var ids) ? NativeJson.Read<IReadOnlyList<string>>(ids.GetRawText()) : [];
}
