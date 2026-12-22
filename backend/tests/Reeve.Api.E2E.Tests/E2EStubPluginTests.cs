using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Loading;

namespace Reeve.Api.E2E.Tests;

public sealed class E2EStubPluginTests : IDisposable
{
    private static readonly E2EStubPlugin Stub = new("acme-widget", "1.2.3", "Acme Widget", "Acme Widget description");

    private readonly string directory = Directory.CreateTempSubdirectory("reeve-e2e-stub").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void A_pool_describes_the_stub_as_its_manifest_declares_it()
    {
        using var manifest = JsonDocument.Parse(TestController.BuildMarketplaceManifest(
            Stub, author: "octocat", capability: "lighting", permissions: ["devices.read"], deviceTypes: ["Climate"]));
        var declared = PluginDeclarations.Read(manifest.RootElement.GetProperty(PluginDeclarationSchema.Member)).Declaration!;

        var described = new PluginTypeDescriber(NullLogger<PluginTypeDescriber>.Instance).Describe(Write(Stub), Stub.PluginTypeId);

        PluginDeclarations.FirstDifference(declared, PluginDeclarations.Of(described)).Should().BeNull();
    }

    [Fact]
    public async Task An_instance_of_the_stub_starts_reports_healthy_and_stops()
    {
        var path = Write(Stub);
        var context = PluginLoadContext.Open(path, Stub.PluginTypeId);
        var assembly = context.LoadPluginAssembly(path);
        var factory = PluginFactoryScan.Find(assembly, Stub.PluginTypeId);

        await using var plugin = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), null!);
        await plugin.StartAsync(CancellationToken.None);
        var health = plugin.GetHealth();
        await plugin.StopAsync(CancellationToken.None);

        health.Status.Should().Be(PluginHealthStatus.Healthy);
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Should().Be(Stub.Version);
    }

    [Fact]
    public void The_same_release_always_has_the_same_digest_and_another_version_has_another_one()
    {
        var again = Stub with { };

        again.Build().Should().Equal(Stub.Build());
        (Stub with { Version = "1.2.4" }).Sha256Hex.Should().NotBe(Stub.Sha256Hex);
    }

    [Fact]
    public void The_asset_url_carries_the_whole_stub()
    {
        var stub = new E2EStubPlugin("acme-widget", "1.2.3-beta.1+7", "Acme & Widget?", "50% off #1 – opis");

        E2EStubPlugin.FromAssetUrl(new Uri(stub.AssetUrl("acme/widget"))).Should().Be(stub);
    }

    private string Write(E2EStubPlugin stub)
    {
        var path = Path.Combine(directory, E2EStubPlugin.EntryAssetName);
        File.WriteAllBytes(path, stub.Build());
        return path;
    }
}
