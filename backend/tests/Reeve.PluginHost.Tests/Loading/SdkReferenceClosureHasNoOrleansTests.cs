using System.Reflection;
using AwesomeAssertions;
using Reeve.Contracts.Scenes;
using Reeve.Discovery.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginDeployment;
using Reeve.PluginObservation;
using Reeve.PluginPackaging.Loading;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class SdkReferenceClosureHasNoOrleansTests
{
    private static readonly Assembly[] SdkAssemblies =
    [
        typeof(IPluginFactory).Assembly,
        typeof(CanonicalDeviceBuilder).Assembly,
        typeof(PluginLoadContext).Assembly,
        typeof(ObservationReplay).Assembly,
        typeof(DiscoveryCandidateEnvelope).Assembly,
        typeof(PluginDeploymentRule).Assembly,
        typeof(SceneSummary).Assembly,
    ];

    [Fact]
    public void The_reference_closure_of_the_SDK_assemblies_resolves_and_holds_no_Orleans_assembly()
    {
        var closure = ClosureOf(SdkAssemblies.Select(assembly => assembly.GetName()));

        closure.Unresolved.Should().BeEmpty();
        closure.Names.Should().NotContain(name => name.StartsWith("Orleans", StringComparison.Ordinal) || name.StartsWith("Reeve.PluginHost.Grains", StringComparison.Ordinal));
    }

    private static (HashSet<string> Names, List<string> Unresolved) ClosureOf(IEnumerable<AssemblyName> roots)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var unresolved = new List<string>();
        var pending = new Stack<AssemblyName>(roots);
        while (pending.TryPop(out var current))
        {
            if (names.Add(current.Name!))
            {
                Resolve(current, unresolved).ToList().ForEach(pending.Push);
            }
        }

        return (names, unresolved);
    }

    private static AssemblyName[] Resolve(AssemblyName name, List<string> unresolved)
    {
        try
        {
            return Assembly.Load(name).GetReferencedAssemblies();
        }
        catch (FileNotFoundException)
        {
            unresolved.Add(name.Name!);
            return [];
        }
    }
}
