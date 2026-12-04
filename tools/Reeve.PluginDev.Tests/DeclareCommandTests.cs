using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.PluginDev.Declare;
using Reeve.PluginDev.TestSupport;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.PluginDev.Tests;

public sealed class DeclareCommandTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Reeve PluginDev Declare " + Guid.NewGuid().ToString("N"));

    public DeclareCommandTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Declare_writes_what_the_code_declares_beside_a_flat_build()
    {
        var manifest = CopyFixture("PluginWithObserver", "observer-fixture");
        var before = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(0, error);
        var written = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        var reading = PluginDeclarations.Read(JsonSerializer.SerializeToElement(written["declared"]));
        reading.Problem.Should().BeNull();
        var described = new PluginTypeDescriber().Describe(new DescribeTypeRequest(
            Path.Combine(Path.GetDirectoryName(manifest)!, "PluginWithObserver.dll"), "observer-fixture"));
        PluginDeclarations.FirstDifference(PluginDeclarations.Of(described), reading.Declaration!).Should().BeNull();
        written.Remove("declared");
        written.ToJsonString().Should().Be(before.ToJsonString());
    }

    [Fact]
    public async Task Declare_keeps_the_order_of_the_members_and_puts_the_section_last_when_it_is_new()
    {
        var manifest = CopyFixture("PluginWithObserver", "observer-fixture");

        await DeclareAsync(manifest);

        JsonNode.Parse(File.ReadAllText(manifest))!.AsObject().Select(member => member.Key)
            .Should().Equal("pluginTypeId", "displayName", "version", "dllAssetName", "minBackendVersion", "declared");
    }

    [Fact]
    public async Task Declare_a_second_time_leaves_the_file_as_it_is()
    {
        var manifest = CopyFixture("PluginWithObserver", "observer-fixture");
        (await DeclareAsync(manifest)).ExitCode.Should().Be(0);
        var bytes = File.ReadAllBytes(manifest);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(manifest, stamp);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(0, error);
        File.ReadAllBytes(manifest).Should().Equal(bytes);
        File.GetLastWriteTimeUtc(manifest).Should().Be(stamp);
        File.ReadAllText(manifest).Should().EndWith("}\n");
    }

    [Fact]
    public async Task Declare_describes_an_assembly_without_a_factory()
    {
        var manifest = CopyFixture("PluginWithBlocksOnly", "blocks-only");

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(0, error);
        var declared = ReadDeclared(manifest);
        declared.Factory.Should().BeNull();
        declared.Parts.Blocks.Select(block => block.BlockTypeId).Should().Equal("blocks-only.counting", "blocks-only.naming");
    }

    [Fact]
    public async Task Declare_with_builds_describes_every_framework_directory()
    {
        var manifest = CopyFixture("PluginWithObserver", "observer-fixture", frameworks: ["net10.0", "net11.0"]);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(0, error);
        ReadDeclared(manifest).Factory!.DisplayName.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Declare_refuses_builds_that_declare_differently()
    {
        var manifest = WriteManifest("variant", "variant.dll", frameworks: ["net10.0", "net11.0"]);
        File.WriteAllBytes(Path.Combine(root, "net10.0", "variant.dll"), CompiledAssemblies.Compile("variant", Plugin("variant", "First name")));
        File.WriteAllBytes(Path.Combine(root, "net11.0", "variant.dll"), CompiledAssemblies.Compile("variant", Plugin("variant", "Second name")));
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("net10.0").And.Contain("net11.0").And.Contain("factory.displayName");
        error.Should().NotContain("First name").And.NotContain("Second name");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_an_assembly_that_exports_several_plugin_types()
    {
        var manifest = CopyFixture("PluginForPool", "pool-fixture");
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("pool-fixture").And.Contain("pool-fixture-bare").And.Contain("one assembly per type");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_a_type_id_the_assembly_does_not_export()
    {
        var manifest = CopyFixture("PluginWithObserver", "no-such-type");
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("type_not_found");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_a_type_id_that_differs_from_the_factory_s_in_case()
    {
        var manifest = CopyFixture("PluginWithObserver", "Observer-Fixture");
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("observer-fixture").And.Contain("Observer-Fixture");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_a_build_that_needs_an_assembly_nobody_provides()
    {
        var shelf = Path.Combine(root, "shelf");
        Directory.CreateDirectory(shelf);
        var dependency = Path.Combine(shelf, "Missing.Dependency.dll");
        File.WriteAllBytes(dependency, CompiledAssemblies.Compile("Missing.Dependency", "namespace Missing { public static class Dependency { public static string Name => \"x\"; } }"));
        var manifest = WriteManifest("needy", "needy.dll");
        var before = File.ReadAllText(manifest);
        File.WriteAllBytes(Path.Combine(root, "needy.dll"), CompiledAssemblies.Compile("needy",
            Plugin("needy", "Needy", description: "Missing.Dependency.Name"), extraReferences: [dependency]));

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("Missing.Dependency").And.Contain("neither among its files nor provided by the plugin host");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_a_build_that_needs_an_assembly_only_the_tool_has()
    {
        var manifest = WriteManifest("tool-bound", "tool-bound.dll");
        var before = File.ReadAllText(manifest);
        File.WriteAllBytes(Path.Combine(root, "tool-bound.dll"), CompiledAssemblies.Compile("tool-bound",
            Plugin("tool-bound", "Tool bound", members: "public object Probe => new Reeve.Infrastructure.Plugins.PluginsOptions();")));

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("Reeve.Infrastructure").And.Contain("neither among its files nor provided by the plugin host");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_reports_a_factory_that_fails_to_describe_itself()
    {
        var manifest = CopyFixture("PluginWithThrowingFactory", "throwing");

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("factory_failed");
    }

    [Fact]
    public async Task Declare_reports_a_factory_whose_description_fails_while_it_is_described()
    {
        var manifest = WriteManifest("faulty", "faulty.dll");
        File.WriteAllBytes(Path.Combine(root, "faulty.dll"), CompiledAssemblies.Compile("faulty",
            Plugin("faulty", "Faulty", description: "Fail()",
                members: "private static string Fail() => throw new System.InvalidOperationException(\"describe fault\");")));

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("factory_failed").And.Contain("describe fault");
    }

    [Fact]
    public async Task Declare_refuses_a_build_whose_types_do_not_all_load()
    {
        var shelf = Path.Combine(root, "shelf");
        Directory.CreateDirectory(shelf);
        var complete = Path.Combine(shelf, "Dependency.dll");
        File.WriteAllBytes(complete, CompiledAssemblies.Compile("Dependency",
            "namespace Dep { public class Base { } public class Other { } }"));
        var manifest = WriteManifest("partial", "partial.dll");
        File.WriteAllBytes(Path.Combine(root, "partial.dll"), CompiledAssemblies.Compile("partial",
            Plugin("partial", "Partial") + "\npublic sealed class NeedsBase : Dep.Base { }", extraReferences: [complete]));
        File.WriteAllBytes(Path.Combine(root, "Dependency.dll"), CompiledAssemblies.Compile("Dependency",
            "namespace Dep { public class Other { } }"));
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("did not load completely");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_a_declaration_that_the_readers_would_refuse()
    {
        var manifest = WriteManifest("nameless", "nameless.dll");
        File.WriteAllBytes(Path.Combine(root, "nameless.dll"), CompiledAssemblies.Compile("nameless",
            Plugin("nameless", "Nameless", description: "null")));
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("invalid_declaration: ").And.Contain("cannot be written").And.Contain("declared.factory.description");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_a_declaration_over_a_bound_with_the_code()
    {
        var manifest = WriteManifest("verbose", "verbose.dll");
        File.WriteAllBytes(Path.Combine(root, "verbose.dll"), CompiledAssemblies.Compile("verbose",
            Plugin("verbose", "Verbose", description: "new string('x', 5000)")));
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("invalid_declaration: declared.factory.description");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_a_declaration_the_install_gate_would_refuse()
    {
        var manifest = WriteManifest("twins", "twins.dll");
        File.WriteAllBytes(Path.Combine(root, "twins.dll"), CompiledAssemblies.Compile("twins",
            Plugin("twins", "Twins").Replace("ConfigurationSchema => []", """
                ConfigurationSchema =>
                [
                    new PluginConfigField("Field", "One", PluginConfigFieldType.Text, false, false, null, null),
                    new PluginConfigField("FIELD", "Two", PluginConfigFieldType.Text, false, false, null, null),
                ]
                """)));
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("invalid_declaration");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_refuses_a_build_that_references_a_newer_sdk_than_the_tool_carries()
    {
        var manifest = CopyFixture("PluginWithObserver", "observer-fixture");
        File.WriteAllText(Path.Combine(root, "PluginWithObserver.deps.json"), DepsWith("Reeve.PluginAbstractions/999.0.0"));
        var before = File.ReadAllText(manifest);

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("references Reeve.PluginAbstractions 999.0.0").And.Contain("Update reeve-plugindev to 999.0.0 or later.");
        File.ReadAllText(manifest).Should().Be(before);
    }

    [Fact]
    public async Task Declare_describes_a_build_whose_deps_file_does_not_name_the_sdk()
    {
        var manifest = CopyFixture("PluginWithObserver", "observer-fixture");
        File.WriteAllText(Path.Combine(root, "PluginWithObserver.deps.json"), DepsWith("Other.Library/1.0.0"));

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(0, error);
        ReadDeclared(manifest).Factory.Should().NotBeNull();
    }

    private static string DepsWith(string library) =>
        $$"""{ "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0" }, "targets": { ".NETCoreApp,Version=v11.0": {} }, "libraries": { "{{library}}": { "type": "package", "serviceable": true, "sha512": "", "path": "x" } } }""";

    [Fact]
    public async Task Declare_refuses_a_wasm_manifest()
    {
        var manifest = Path.Combine(root, "reeve-plugin.json");
        File.WriteAllText(manifest, """{ "pluginTypeId": "x", "loader": "wasm", "dllAssetName": "x.wasm" }""");

        var (exitCode, error) = await DeclareAsync(manifest);

        exitCode.Should().Be(1);
        error.Should().Contain("wasm");
    }

    [Fact]
    public async Task Declare_without_the_manifest_file_exits_with_two()
    {
        var (exitCode, error) = await DeclareAsync(Path.Combine(root, "missing.json"));

        exitCode.Should().Be(2);
        error.Should().Contain("missing.json");
    }

    private static string Plugin(string typeId, string displayName, string description = "\"Fixture\"", string members = "") =>
        $$"""
        using Reeve.PluginAbstractions;
        public sealed class DeclareFactory : IPluginFactory
        {
            public string PluginTypeId => "{{typeId}}";
            public string DisplayName => "{{displayName}}";
            public string Description => {{description}};
            public PluginCategory Category => PluginCategory.Input;
            public System.Collections.Generic.IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
            {{members}}
            public IReevePlugin Create(System.Guid instanceId, System.Collections.Generic.IReadOnlyDictionary<string, string> config, IPluginHostServices host)
                => throw new System.NotSupportedException();
        }
        public sealed class DeclareRegistration : IPluginRegistration
        {
            public System.Collections.Generic.IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new DeclareFactory()];
        }
        """;

    private static PluginDeclaration ReadDeclared(string manifest)
    {
        var node = JsonNode.Parse(File.ReadAllText(manifest))!["declared"];
        var reading = PluginDeclarations.Read(JsonSerializer.SerializeToElement(node));
        reading.Problem.Should().BeNull();
        return reading.Declaration!;
    }

    private string WriteManifest(string pluginTypeId, string dll, string[]? frameworks = null)
    {
        var manifest = new JsonObject
        {
            ["pluginTypeId"] = pluginTypeId,
            ["displayName"] = "Fixture",
            ["version"] = "1.0.0",
            ["dllAssetName"] = dll,
            ["minBackendVersion"] = "1.0.0",
        };
        if (frameworks is not null)
        {
            var builds = new JsonArray();
            foreach (var framework in frameworks)
            {
                builds.Add(new JsonObject { ["targetFramework"] = framework });
                Directory.CreateDirectory(Path.Combine(root, framework));
            }

            manifest["builds"] = builds;
        }

        var path = Path.Combine(root, "reeve-plugin.json");
        File.WriteAllText(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    private string CopyFixture(string fixture, string pluginTypeId, string[]? frameworks = null)
    {
        var manifest = WriteManifest(pluginTypeId, fixture + ".dll", frameworks);
        foreach (var target in frameworks is null ? [root] : frameworks.Select(framework => Path.Combine(root, framework)))
        {
            foreach (var file in Directory.EnumerateFiles(FixtureBuilds.Directory(fixture)))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
        }

        return manifest;
    }

    private static async Task<(int ExitCode, string Error)> DeclareAsync(string manifest)
    {
        var previous = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            var exitCode = await DeclareCommand.RunAsync(["--manifest", manifest], NullLogger.Instance);
            return (exitCode, captured.ToString());
        }
        finally
        {
            Console.SetError(previous);
        }
    }
}
