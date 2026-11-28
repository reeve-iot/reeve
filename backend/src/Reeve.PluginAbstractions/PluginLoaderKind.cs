namespace Reeve.PluginAbstractions;

/// <summary>Which loader runs a plugin: the native managed-DLL/ALC lane, or the sandboxed WASM lane.</summary>
public enum PluginLoaderKind
{
    Native = 0,
    Wasm = 1,
}
