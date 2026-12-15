using System.Reflection;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Scripting;

public static class WorkflowScriptingMetadata
{
    private static readonly Lazy<WorkflowScriptingMetadataResponse> _metadata =
        new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    public static WorkflowScriptingMetadataResponse Get() => _metadata.Value;

    private static WorkflowScriptingMetadataResponse Build()
    {
        var globals = CSharpScriptEnvironment.Globals
            .Select(g => new ScriptGlobalResponse(g.Name, g.TypeName, g.Description, g.Example))
            .ToArray();

        var referencedAssemblies = CSharpScriptEnvironment.ReferencedAssemblies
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

        return new WorkflowScriptingMetadataResponse(globals, [.. CSharpScriptEnvironment.Imports], referencedAssemblies, hostMembers);
    }
}
