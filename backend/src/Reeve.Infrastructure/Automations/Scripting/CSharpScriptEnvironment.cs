using System.Reflection;
using Reeve.Contracts;
using Reeve.PluginAbstractions;

using ReeveWorkflow.Abstractions;
namespace Reeve.Infrastructure.Automations.Scripting;

public static class CSharpScriptEnvironment
{
    public static IReadOnlyList<Assembly> ReferencedAssemblies { get; } =
    [
        typeof(CSharpScriptContext).Assembly,
        typeof(System.Text.Json.JsonSerializer).Assembly,
        typeof(Microsoft.CSharp.RuntimeBinder.Binder).Assembly,
        typeof(Reeve.Contracts.TypedDeviceSummaryResponse).Assembly,
        typeof(Reeve.Contracts.Devices.LogicalDeviceDto).Assembly,
        typeof(Reeve.Contracts.Devices.DeviceSummary).Assembly,
    ];

    public static IReadOnlyList<string> Imports { get; } =
    [
        "System",
        "System.Collections.Generic",
        "System.Linq",
        "System.Threading",
        "System.Threading.Tasks",
        "System.Text.Json",
        "Reeve.PluginAbstractions",
        "Reeve.Contracts",
        "Reeve.Contracts.Devices.Canonical",
        "Reeve.Contracts.Devices",
        "Reeve.Contracts.Scenes",
        "Reeve.Contracts.Household",
        "Reeve.Contracts.Automations",
    ];

    public static IReadOnlyList<ScriptGlobalDescriptor> Globals { get; } =
    [
        new(
            Name: "Input",
            TypeName: "IReadOnlyDictionary<string, object?>",
            Description: "The block's input values, keyed by input-port name. Read-only.",
            Example: "var name = (string)Input[\"name\"];"),
        new(
            Name: "Output",
            TypeName: "IDictionary<string, object?>",
            Description: "The block's output values, keyed by output-port name. Assign to expose results to downstream blocks.",
            Example: "Output[\"result\"] = 42;"),
        new(
            Name: "Logger",
            TypeName: "ILogger",
            Description: "Logs from the script, attributed to the workflow execution.",
            Example: "Logger.LogInformation(\"Hello from script\");"),
        new(
            Name: "CancellationToken",
            TypeName: "CancellationToken",
            Description: "The execution's cancellation token. Pass it to async calls so the script stops promptly when the run is cancelled.",
            Example: "await Task.Delay(1000, CancellationToken);"),
        new(
            Name: "Host",
            TypeName: "IScriptHostServices",
            Description: "The curated, typed host facade: control devices, activate scenes, trigger workflows, read/write helpers, send notifications, and more — all authorized as the workflow owner.",
            Example: "var devices = await Host.ListDevicesAsync();"),
    ];

    private static readonly Lazy<WorkflowScriptingMetadataResponse> _metadata =
        new(BuildMetadataCore, LazyThreadSafetyMode.ExecutionAndPublication);

    public static WorkflowScriptingMetadataResponse BuildMetadata() => _metadata.Value;

    private static WorkflowScriptingMetadataResponse BuildMetadataCore()
    {
        var globals = Globals
            .Select(g => new ScriptGlobalResponse(g.Name, g.TypeName, g.Description, g.Example))
            .ToArray();

        var referencedAssemblies = ReferencedAssemblies
            .Select(a => { var n = a.GetName(); return n.Name ?? n.FullName; })
            .ToArray();

        var type = typeof(IScriptHostServices);
        var descriptionByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var attr = property.GetCustomAttribute<ScriptApiDocAttribute>();
            if (attr is not null)
                descriptionByName[property.Name] = attr.Description;
        }
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            var attr = method.GetCustomAttribute<ScriptApiDocAttribute>();
            if (attr is not null)
                descriptionByName[method.Name] = attr.Description;
        }

        var hostMembers = CSharpScriptHostSurface.GetMembers()
            .Select(m => new ScriptHostMemberResponse(
                m.Name,
                m.Signature,
                descriptionByName.TryGetValue(m.Name, out var description) ? description : string.Empty))
            .ToArray();

        return new WorkflowScriptingMetadataResponse(globals, Imports, referencedAssemblies, hostMembers);
    }
}

public sealed record ScriptGlobalDescriptor(string Name, string TypeName, string Description, string? Example);
