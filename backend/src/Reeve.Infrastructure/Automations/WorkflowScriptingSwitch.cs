using Reeve.Application.Configuration;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations;

public static class WorkflowScriptingSwitch
{
    public const string RefusedStartCode = "scripting-switched-off";

    public static bool Holds(string? definitionJson) =>
        WorkflowDefinitionBlockTypes.Collect(definitionJson)
            .Any(IsScriptBlockId);

    public static bool IsScriptBlockId(string blockTypeId) =>
        string.Equals(blockTypeId, ScriptBlockTypeId, StringComparison.OrdinalIgnoreCase);

    public static string MayHoldPattern { get; } = "%" + ScriptBlockTypeId + "%";

    private static string ScriptBlockTypeId => new CSharpScriptBlockFactory().BlockTypeId;

    public static void Ensure(IDeploymentCapabilities capabilities, string? definitionJson, string what)
    {
        if (capabilities.IsOn(CapabilitySwitches.CSharpScripting)) return;
        if (Holds(definitionJson))
            throw Refusal(what);
    }

    public static CapabilitySwitchedOffException Refusal(string what) => new(CapabilitySwitches.CSharpScripting, what);
}
