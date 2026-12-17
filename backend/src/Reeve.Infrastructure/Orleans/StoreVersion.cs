using System.Reflection;

namespace Reeve.Infrastructure.OrleansStore;

public readonly record struct StoreVersion(string Value)
{
    public const int Revision = 1;

    public static StoreVersion Current { get; } = new($"{OrleansPackageVersion()}+store.{Revision}");

    public override string ToString() => Value;

    private static string OrleansPackageVersion() =>
        typeof(global::Orleans.Runtime.GrainId).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion
            .Split('+')[0];
}
