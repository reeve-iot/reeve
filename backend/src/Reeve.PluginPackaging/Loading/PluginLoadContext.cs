using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;

namespace Reeve.PluginPackaging.Loading;

public sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string assemblyPath, string name) : base(name, isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(assemblyPath);
    }

    public static PluginLoadContext Open(string assemblyPath, string name)
    {
        try
        {
            return new PluginLoadContext(assemblyPath, name);
        }
        catch (Exception exception)
        {
            throw NotLoadable(assemblyPath, exception);
        }
    }

    [RequiresUnreferencedCode("Loads a plugin assembly by path.")]
    public Assembly LoadPluginAssembly(string assemblyPath)
    {
        try
        {
            return LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException or ArgumentException)
        {
            throw NotLoadable(assemblyPath, exception);
        }
    }

    public void Retire()
    {
        Unload();
        FrameworkTypeCaches.Release();
    }

    internal static PluginLoadException NotLoadable(string assemblyPath, Exception exception) =>
        new(
            PluginLoadCodes.AssemblyNotLoadable,
            $"The assembly '{Path.GetFileName(assemblyPath)}' cannot be loaded ({exception.GetType().Name}).",
            exception);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "A plugin context only exists where assemblies are loaded from disk.")]
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (HostSharedAssemblies.IsShared(assemblyName.Name))
        {
            return null;
        }

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}
