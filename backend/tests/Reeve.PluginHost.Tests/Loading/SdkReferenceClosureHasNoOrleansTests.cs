using System.Reflection;
using AwesomeAssertions;
using Reeve.PluginPackaging.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class SdkReferenceClosureHasNoOrleansTests
{
    [Fact]
    public void SdkReferenceClosureHasNoOrleans()
    {
        var path = PoolFixtureAssemblies.PathOf("PluginForPool");
        var plugin = new PluginLoadContext(path, "closure-" + Guid.NewGuid()).LoadFromAssemblyPath(path);
        var roots = plugin.GetReferencedAssemblies()
            .Where(reference => reference.Name!.StartsWith("Reeve", StringComparison.Ordinal))
            .ToArray();

        var closure = ClosureOf(roots);

        roots.Should().NotBeEmpty();
        closure.Should().Contain(roots.Select(root => root.Name!));
        closure.Should().NotContain(name => name.StartsWith("Orleans", StringComparison.Ordinal) || name.StartsWith("Reeve.PluginHost.Grains", StringComparison.Ordinal));
    }

    private static HashSet<string> ClosureOf(IEnumerable<AssemblyName> roots)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<AssemblyName>(roots);
        while (pending.TryPop(out var current))
        {
            if (seen.Add(current.Name!))
            {
                ReferencesOf(current).ToList().ForEach(pending.Push);
            }
        }

        return seen;
    }

    private static AssemblyName[] ReferencesOf(AssemblyName name)
    {
        try
        {
            return Assembly.Load(name).GetReferencedAssemblies();
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }
}
