using System.Reflection;
using System.Runtime.Loader;

namespace Reeve.Api;

public static class E2ESurface
{
    public const string EnvironmentName = "E2E";
    public const string AssemblyName = "Reeve.Api.E2E";

    public static void AddWhenDeclared(IServiceCollection services, IHostEnvironment environment, string applicationDirectory)
    {
        if (!environment.IsEnvironment(EnvironmentName))
        {
            return;
        }

        var path = Path.Combine(applicationDirectory, AssemblyName + ".dll");
        if (!File.Exists(path))
        {
            throw new E2ESurfaceMissingException(path);
        }

        var declaration = Load(path).GetCustomAttribute<E2ESurfaceModuleAttribute>()
            ?? throw new E2ESurfaceMissingException(path);
        ((IE2ESurfaceModule)Activator.CreateInstance(declaration.ModuleType)!).AddTo(services);
    }

    private static Assembly Load(string path) =>
        AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == AssemblyName)
        ?? AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
}

public interface IE2ESurfaceModule
{
    void AddTo(IServiceCollection services);
}

[AttributeUsage(AttributeTargets.Assembly)]
public sealed class E2ESurfaceModuleAttribute(
    [property: System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    Type moduleType) : Attribute
{
    public Type ModuleType { get; } = moduleType;
}
