using System.Reflection;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLoaderCanonicalMapInitTests
{
    private const string AuthoringShim = """
        namespace Reeve.PluginAuthoring.Commands
        {
            public sealed class WireMap<T>
            {
                public WireMap(string canonicalToken, System.Collections.Generic.IReadOnlyCollection<string> allowed)
                {
                    if (!System.Linq.Enumerable.Contains(allowed, canonicalToken))
                    {
                        throw new System.ArgumentException(
                            $"Canonical token '{canonicalToken}' is not one of [{string.Join(", ", allowed)}].");
                    }
                }
            }
        }

        namespace Reeve.PluginAuthoring.Values
        {
            public sealed class ValueMap<T>
            {
                public ValueMap(string canonicalToken, System.Collections.Generic.IReadOnlyCollection<string> allowed)
                {
                    if (!System.Linq.Enumerable.Contains(allowed, canonicalToken))
                    {
                        throw new System.ArgumentException(
                            $"Canonical token '{canonicalToken}' is not one of [{string.Join(", ", allowed)}].");
                    }
                }
            }
        }
        """;

    private const string HostTokens = """
        namespace Fixture.Contracts
        {
            public static class VacuumCommandTokens
            {
                public const string Start = "start";
                public const string ReturnToBase = "return_to_base";
                public static System.Collections.Generic.IReadOnlyList<string> All { get; } =
                    new[] { Start, ReturnToBase };
            }
        }
        """;

    [Fact]
    public void Reports_a_plugin_whose_canonical_map_static_ctor_throws_on_a_stale_token()
    {
        var assembly = Compile("StalePlugin", AuthoringShim, HostTokens, """
            namespace Fixture.Plugin
            {
                public static class StaleTranslator
                {
                    // "returnToBase" is not in the host's All set, which carries
                    // "return_to_base", so this throws while the type initialises.
                    private static readonly Reeve.PluginAuthoring.Commands.WireMap<string> VacuumMap =
                        new("returnToBase", Fixture.Contracts.VacuumCommandTokens.All);

                    public static bool Ready => VacuumMap is not null;
                }
            }
            """);

        var failures = PluginLoader.ForceCanonicalMapInitialization(assembly);

        failures.Should().HaveCount(1, "exactly one canonical-map holder in this assembly is poisoned");
        failures[0].TypeName.Should().Be("Fixture.Plugin.StaleTranslator");
        failures[0].Message.Should().Contain("returnToBase",
            "the report must name the stale token the plugin inlined, or an operator cannot act on it");
        failures[0].Message.Should().Contain("return_to_base",
            "and the value the host actually accepts");
    }

    [Fact]
    public void Reports_nothing_for_a_plugin_whose_canonical_maps_initialise_cleanly()
    {
        var assembly = Compile("FreshPlugin", AuthoringShim, HostTokens, """
            namespace Fixture.Plugin
            {
                public static class FreshTranslator
                {
                    private static readonly Reeve.PluginAuthoring.Commands.WireMap<string> VacuumMap =
                        new(Fixture.Contracts.VacuumCommandTokens.ReturnToBase,
                            Fixture.Contracts.VacuumCommandTokens.All);

                    public static bool Ready => VacuumMap is not null;
                }
            }
            """);

        PluginLoader.ForceCanonicalMapInitialization(assembly).Should().BeEmpty(
            "a plugin built against the current SDK must load silently");
    }

    [Fact]
    public void Detects_ValueMap_holders_as_well_as_WireMap_holders()
    {
        var assembly = Compile("ValueMapPlugin", AuthoringShim, HostTokens, """
            namespace Fixture.Plugin
            {
                public static class ValueTranslator
                {
                    private static readonly Reeve.PluginAuthoring.Values.ValueMap<string> Map =
                        new("returnToBase", Fixture.Contracts.VacuumCommandTokens.All);

                    public static bool Ready => Map is not null;
                }
            }
            """);

        var failures = PluginLoader.ForceCanonicalMapInitialization(assembly);

        failures.Should().ContainSingle().Which.TypeName.Should().Be("Fixture.Plugin.ValueTranslator");
    }

    [Fact]
    public void Leaves_types_that_hold_no_canonical_map_untouched()
    {
        var assembly = Compile("SideEffectPlugin", AuthoringShim, HostTokens, """
            namespace Fixture.Plugin
            {
                public static class UnrelatedStaticState
                {
                    // Would throw if forced -- it must NOT be.
                    private static readonly string Boom = ThrowingInitialiser();

                    private static string ThrowingInitialiser() =>
                        throw new System.InvalidOperationException("this static ctor must not be forced");

                    public static string Value => Boom;
                }
            }
            """);

        PluginLoader.ForceCanonicalMapInitialization(assembly).Should().BeEmpty(
            "a type holding no canonical map is out of scope and must not have its initialiser forced");
    }

    [Fact]
    public void Reports_every_poisoned_holder_not_merely_the_first()
    {
        var assembly = Compile("TwoBadPlugin", AuthoringShim, HostTokens, """
            namespace Fixture.Plugin
            {
                public static class FirstTranslator
                {
                    private static readonly Reeve.PluginAuthoring.Commands.WireMap<string> M =
                        new("returnToBase", Fixture.Contracts.VacuumCommandTokens.All);
                    public static bool Ready => M is not null;
                }

                public static class SecondTranslator
                {
                    private static readonly Reeve.PluginAuthoring.Values.ValueMap<string> M =
                        new("alsoStale", Fixture.Contracts.VacuumCommandTokens.All);
                    public static bool Ready => M is not null;
                }
            }
            """);

        var failures = PluginLoader.ForceCanonicalMapInitialization(assembly);

        failures.Select(f => f.TypeName).Should().BeEquivalentTo(
            ["Fixture.Plugin.FirstTranslator", "Fixture.Plugin.SecondTranslator"],
            "stopping at the first failure would hide the rest of the blast radius");
    }

    private static Assembly Compile(string name, params string[] sources)
    {
        var compilation = CSharpCompilation.Create(
            name,
            sources.Select(source => CSharpSyntaxTree.ParseText(source)),
            FrameworkReferences.Value,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Disable));

        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        emitted.Success.Should().BeTrue(
            "the fixture assembly must compile:\n" + string.Join("\n", emitted.Diagnostics));
        image.Position = 0;

        var alc = new System.Runtime.Loader.AssemblyLoadContext(name, isCollectible: false);
        return alc.LoadFromStream(image);
    }

    private static readonly Lazy<MetadataReference[]> FrameworkReferences = new(() =>
    {
        var frameworkDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return new[] { "System.Private.CoreLib.dll", "System.Runtime.dll", "System.Collections.dll", "System.Linq.dll" }
            .Select(file => (MetadataReference)MetadataReference.CreateFromFile(Path.Combine(frameworkDir, file)))
            .ToArray();
    });
}
