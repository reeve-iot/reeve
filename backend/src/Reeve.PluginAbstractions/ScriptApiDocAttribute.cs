namespace Reeve.PluginAbstractions;

/// <summary>Attaches a human-readable description to a public <see cref="IScriptHostServices"/> member
/// so the scripting cheatsheet can source it directly, not from a parallel name→string map.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class ScriptApiDocAttribute(string description) : Attribute
{
    /// <summary>Human-readable description of this host-facade member for the script cheatsheet.</summary>
    public string Description { get; } = description;
}
