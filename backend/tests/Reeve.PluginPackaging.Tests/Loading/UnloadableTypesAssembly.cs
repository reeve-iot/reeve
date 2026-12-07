using System.Reflection;

namespace Reeve.PluginPackaging.Tests.Loading;

internal sealed class UnloadableTypesAssembly(string name, Exception[] loaderExceptions, params Type?[] types) : Assembly
{
    public override AssemblyName GetName() => new(name);

    public override Type[] GetTypes() =>
        throw new ReflectionTypeLoadException(types, loaderExceptions);
}
