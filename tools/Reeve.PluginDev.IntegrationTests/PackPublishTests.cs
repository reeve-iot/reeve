using System.IO.Compression;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginDev.TestSupport;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Reeve.Tests.Shared;
using static Reeve.PluginDev.TestSupport.PackHarness;

namespace Reeve.PluginDev.IntegrationTests;

public sealed class PackPublishTests : IAsyncLifetime
{
    private static string FixtureFramework => TestBuildOutput.FixtureTargetFramework;
    private static int FixtureMajor => int.Parse(FixtureFramework.AsSpan(3, FixtureFramework.Length - 5));
    private const string FixtureVersion = "1.0.0-fixture";
    private const string FixtureSdkVersion = "1.0.0-fixture";
    private readonly string root = Path.Combine(Path.GetTempPath(), "ReevePluginPublishTests_" + Guid.NewGuid().ToString("N"));

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"),
            $"<Project><PropertyGroup><RestorePackagesPath>{Path.Combine(root, "packages")}</RestorePackagesPath></PropertyGroup></Project>");
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_single_framework_pack_writes_a_list_of_one_build()
    {
        var fixture = await CreateFixtureAsync(FixtureOptions.Plain, FixtureFramework);
        var output = Path.Combine(root, "single-packed");

        var result = await RunPackAsync(fixture.Project, fixture.Manifest, output, runner: null);

        result.ExitCode.Should().Be(0, result.Error);
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "reeve-plugin.json")));
        var builds = manifest.RootElement.GetProperty("builds").EnumerateArray().ToArray();
        builds.Should().ContainSingle();
        builds[0].GetProperty("targetFramework").GetString().Should().Be(FixtureFramework);
        builds[0].TryGetProperty("signature", out _).Should().BeFalse();
        File.Exists(Path.Combine(output, FixtureFramework, "FixturePlugin.dll")).Should().BeTrue();
        File.Exists(Path.Combine(output, FixtureFramework, "Only.Via.Shared.dll")).Should().BeFalse("it is reachable only through the host-shared package");
    }

    [Fact]
    public async Task A_signed_release_of_a_real_publish_carries_no_debug_symbols_and_verifies_after_the_host_extracts_its_layer()
    {
        var fixture = await CreateFixtureAsync(FixtureOptions.ProjectReference, FixtureFramework);
        var (keyPath, publicKey) = await CreateKeyAsync(root, "publisher");
        var output = Path.Combine(root, "signed-packed");

        var result = await RunPackAsync(fixture.Project, fixture.Manifest, output, runner: null, ["--key", keyPath, "--signed-by", "reeve"]);

        result.ExitCode.Should().Be(0, result.Error);
        var layer = await File.ReadAllBytesAsync(Path.Combine(output, "layer.tar"));
        (await OciTarExtractor.ExtractToMemoryAsync(layer, new PluginsOptions().MaxAssetSizeBytes)).Keys
            .Should().Contain($"{FixtureFramework}/Fixture.Library.dll")
            .And.NotContain(name => name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        var manifestJson = await File.ReadAllTextAsync(Path.Combine(output, "reeve-plugin.json"));
        var manifest = PluginRepositoryService.ParseManifest(manifestJson);
        var installed = Path.Combine(root, "signed-installed");
        (await OciTarExtractor.ExtractAsync(layer, installed, [$"{FixtureFramework}/{manifest.DllAssetName}"],
            new PluginsOptions().MaxAssetSizeBytes)).Should().BeTrue();

        var verified = PluginRepositoryService.VerifyStagedArtifact(manifest, manifestJson, installed, installed,
            [new SigningKeyCandidate(publicKey, "reeve", Pinned: true)])!;

        verified.Signature.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public async Task A_published_build_is_declared_in_the_packed_manifest()
    {
        var fixture = await CreateFixtureAsync(FixtureOptions.Plain, FixtureFramework);
        var output = Path.Combine(root, "declared-packed");

        var result = await RunPackAsync(fixture.Project, fixture.Manifest, output, runner: null);

        result.ExitCode.Should().Be(0, result.Error);
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "reeve-plugin.json")));
        manifest.RootElement.TryGetProperty("declared", out var section).Should().BeTrue();
        var reading = PluginDeclarations.Read(section);
        reading.Problem.Should().BeNull();
        reading.Declaration.Should().NotBeNull();
        reading.Declaration!.Factory.Should().BeNull();
    }

    [Fact]
    public async Task A_restore_never_writes_to_the_package_store_the_environment_names()
    {
        var fixture = await CreateFixtureAsync(FixtureOptions.Plain, FixtureFramework);
        var store = Path.Combine(root, "environment-store");
        Directory.CreateDirectory(store);

        var result = await WithEnvironmentAsync("NUGET_PACKAGES", store,
            () => RunPackAsync(fixture.Project, fixture.Manifest, Path.Combine(root, "isolated"), runner: null));

        result.ExitCode.Should().Be(0, result.Error);
        Directory.GetFileSystemEntries(store).Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_with_a_project_reference_packs_its_referenced_assembly()
    {
        var fixture = await CreateFixtureAsync(FixtureOptions.ProjectReference, FixtureFramework);
        var output = Path.Combine(root, "referenced");

        var result = await RunPackAsync(fixture.Project, fixture.Manifest, output, runner: null);

        result.ExitCode.Should().Be(0, result.Error);
        File.Exists(Path.Combine(output, FixtureFramework, "Fixture.Library.dll")).Should().BeTrue();
    }

    [Fact]
    public async Task A_host_shared_assembly_above_what_the_framework_provides_is_refused_with_the_package_that_pulled_it()
    {
        var fixture = await CreateFixtureAsync(FixtureOptions.NewerSharedAssembly, FixtureFramework);

        var result = await RunPackAsync(fixture.Project, fixture.Manifest, Path.Combine(root, "packed"), runner: null);

        result.ExitCode.Should().Be(1);
        result.Error.Should().Contain($"pulled in by package Fixture.Dependency {FixtureVersion}");
        result.Error.Should().Contain("Microsoft.Extensions.Logging.Abstractions");
        result.Error.Should().Contain(FixtureFramework);
        Directory.Exists(Path.Combine(root, "packed")).Should().BeFalse();
    }

    private enum FixtureOptions { Plain, ProjectReference, NewerSharedAssembly }

    private async Task<(string Root, string Project, string Manifest)> CreateFixtureAsync(FixtureOptions options, string frameworks)
    {
        var fixture = Path.Combine(root, options.ToString().ToLowerInvariant());
        var packages = Path.Combine(fixture, "feed");
        Directory.CreateDirectory(packages);
        var newerMajor = FixtureMajor + 1;
        await File.WriteAllTextAsync(Path.Combine(fixture, "NuGet.Config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="fixture" value="{packages}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <clear />
                <packageSource key="nuget.org">
                  <package pattern="Microsoft.NETCore.App.Ref" />
                  <package pattern="Microsoft.AspNetCore.App.Ref" />
                </packageSource>
                <packageSource key="fixture">
                  <package pattern="Reeve.PluginAbstractions" />
                  <package pattern="Only.Via.Shared" />
                  <package pattern="Fixture.Dependency" />
                  <package pattern="Microsoft.Extensions.Logging.Abstractions" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        var fixtureFramework = frameworks.Split(';')[0];
        var sharedNames = "Reeve.PluginAbstractions\nMicrosoft.Extensions.Logging.Abstractions\n";
        await File.WriteAllTextAsync(Path.Combine(fixture, "HostSharedAssemblies.txt"), sharedNames);
        await WritePackageAsync(packages, "Reeve.PluginAbstractions", FixtureSdkVersion, new Dictionary<string, string>
        {
            [$"buildTransitive/{fixtureFramework}/Reeve.PluginAbstractions.targets"] = "<Project><PropertyGroup><ReeveHostSharedAssembliesFile Condition=\"'$(ReeveHostSharedAssembliesFile)' == ''\">$(MSBuildThisFileDirectory)HostSharedAssemblies.txt</ReeveHostSharedAssembliesFile></PropertyGroup></Project>",
            [$"buildTransitive/{fixtureFramework}/HostSharedAssemblies.txt"] = sharedNames,
            [$"lib/{fixtureFramework}/Reeve.PluginAbstractions.dll"] = Convert.ToBase64String(await File.ReadAllBytesAsync(typeof(PackCommand).Assembly.Location))
        }, binaryEntries: [$"lib/{fixtureFramework}/Reeve.PluginAbstractions.dll"],
            dependencies: new Dictionary<string, string> { ["Only.Via.Shared"] = FixtureVersion }, frameworkReference: ("Microsoft.AspNetCore.App", fixtureFramework));
        await WritePackageAsync(packages, "Only.Via.Shared", FixtureVersion, new Dictionary<string, string>
        {
            [$"lib/{fixtureFramework}/Only.Via.Shared.dll"] = Convert.ToBase64String(BuildAssembly("Only.Via.Shared"))
        }, binaryEntries: [$"lib/{fixtureFramework}/Only.Via.Shared.dll"]);
        var packageReferences = $"<PackageReference Include=\"Reeve.PluginAbstractions\" Version=\"{FixtureSdkVersion}\" />";
        var projectReferences = "";
        var source = "public sealed class Plugin { public string Name => typeof(object).FullName!; }";
        if (options == FixtureOptions.ProjectReference)
        {
            var library = Path.Combine(root, "library-project");
            Directory.CreateDirectory(library);
            await File.WriteAllTextAsync(Path.Combine(library, "Fixture.Library.csproj"), $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{fixtureFramework}</TargetFramework></PropertyGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(library, "Marker.cs"), "public static class Marker { public static int Value => 7; }");
            projectReferences = $"<ProjectReference Include=\"{Path.Combine(library, "Fixture.Library.csproj")}\" />";
            source = "public sealed class Plugin { public int Value => Marker.Value; }";
        }
        if (options == FixtureOptions.NewerSharedAssembly)
        {
            var sharedRoot = Path.Combine(root, "shared-project");
            Directory.CreateDirectory(sharedRoot);
            File.Copy(Path.Combine(fixture, "NuGet.Config"), Path.Combine(sharedRoot, "NuGet.Config"));
            var sharedProject = Path.Combine(sharedRoot, "Shared.csproj");
            await File.WriteAllTextAsync(sharedProject, $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{fixtureFramework}</TargetFramework><AssemblyName>Microsoft.Extensions.Logging.Abstractions</AssemblyName><AssemblyVersion>{newerMajor}.0.0.0</AssemblyVersion></PropertyGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(sharedRoot, "Shared.cs"), "public sealed class SharedAssemblyFixture { }");
            await RunProcessAsync("dotnet", ["build", sharedProject, "--configuration", "Release", "--output", Path.Combine(sharedRoot, "shared-out")]);
            var highAssembly = await File.ReadAllBytesAsync(Path.Combine(sharedRoot, "shared-out", "Microsoft.Extensions.Logging.Abstractions.dll"));
            var sharedAsset = $"lib/{fixtureFramework}/Microsoft.Extensions.Logging.Abstractions.dll";
            await WritePackageAsync(packages, "Microsoft.Extensions.Logging.Abstractions", $"{newerMajor}.0.0-fixture", new Dictionary<string, string>
            {
                [sharedAsset] = Convert.ToBase64String(highAssembly)
            }, binaryEntries: [sharedAsset]);
            await WritePackageAsync(packages, "Fixture.Dependency", FixtureVersion, new Dictionary<string, string>(),
                dependencies: new Dictionary<string, string> { ["Microsoft.Extensions.Logging.Abstractions"] = $"{newerMajor}.0.0-fixture" });
            packageReferences += $"<PackageReference Include=\"Fixture.Dependency\" Version=\"{FixtureVersion}\" />";
        }
        await File.WriteAllTextAsync(Path.Combine(fixture, "Plugin.cs"), source);
        var project = Path.Combine(fixture, "Fixture.csproj");
        await File.WriteAllTextAsync(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>{frameworks}</TargetFrameworks><AssemblyName>FixturePlugin</AssemblyName><EnableDynamicLoading>true</EnableDynamicLoading></PropertyGroup>
              <ItemGroup>{packageReferences}{projectReferences}</ItemGroup>
            </Project>
            """);
        var manifest = Path.Combine(fixture, "reeve-plugin.json");
        await WriteManifestAsync(manifest, "1.0.0");
        return (fixture, project, manifest);
    }

    private static async Task WritePackageAsync(string folder, string id, string version, IReadOnlyDictionary<string, string> entries,
        IReadOnlyCollection<string>? binaryEntries = null, IReadOnlyDictionary<string, string>? dependencies = null,
        (string Name, string Framework)? frameworkReference = null)
    {
        var path = Path.Combine(folder, $"{id}.{version}.nupkg");
        await using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        var nuspec = zip.CreateEntry($"{id}.nuspec");
        await using (var writer = new StreamWriter(nuspec.Open()))
        {
            var dependencyXml = dependencies is null ? "" : "<dependencies>" + string.Concat(dependencies.Select(dependency => $"<dependency id=\"{dependency.Key}\" version=\"{dependency.Value}\" />")) + "</dependencies>";
            var frameworkXml = frameworkReference is null ? "" : $"<frameworkReferences><group targetFramework=\"{frameworkReference.Value.Framework}\"><frameworkReference name=\"{frameworkReference.Value.Name}\" /></group></frameworkReferences>";
            await writer.WriteAsync($"<package><metadata><id>{id}</id><version>{version}</version><authors>fixture</authors><description>fixture</description>{dependencyXml}{frameworkXml}</metadata></package>");
        }
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            await using var stream = entry.Open();
            if (binaryEntries?.Contains(name) == true)
            {
                await using var data = new MemoryStream(Convert.FromBase64String(content));
                await data.CopyToAsync(stream);
            }
            else
            {
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(content);
            }
        }
    }

    private static async Task RunProcessAsync(string file, string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var error = await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException($"{file} failed: {error}\n{await stdout}");
    }
}
