using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPluginTypesFactoryAtTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "factory-at-" + Guid.NewGuid().ToString("N"));
    private readonly IPoolReplicas replicas = Substitute.For<IPoolReplicas>();

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void The_pooled_factory_the_registry_holds_at_that_path_is_selected_at_its_registered_version()
    {
        var directory = Stage("PluginForPool", "PluginForPool.dll", "pool-fixture");
        var assemblyPath = Path.Combine(directory, "PluginForPool.dll");
        var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
        var registered = PooledFactories.FactoriesOver(replicas, Calls(), new PooledBindings(), TimeProvider.System)
            .Create("pool-fixture", "3.0.0", assemblyPath, PooledFactories.MinimalDeclaration);
        registry.TryRegister(registered, PluginFactoryOrigin.HotNativeInstall, "3.0.0").Should().BeTrue();

        var selection = Types(registry).FactoryAt("pool-fixture", assemblyPath);

        var selected = selection.Should().BeOfType<PooledTypeSelection.Selected>().Subject;
        selected.Factory.Should().BeSameAs(registered, "the registry's factory at that path is the one an instance runs");
        selected.Version.Should().Be("3.0.0");
    }

    [Fact]
    public void A_path_with_no_manifest_beside_it_is_refused_as_manifest_missing()
    {
        var directory = NewDirectory();

        var selection = Types(PooledFactories.EmptyRegistry(TimeProvider.System)).FactoryAt("pool-fixture", Path.Combine(directory, "Orphan.dll"));

        var refused = selection.Should().BeOfType<PooledTypeSelection.Refused>().Subject;
        refused.Code.Should().Be("manifest_missing");
        refused.Problem.Should().Contain("Orphan.dll");
    }

    [Fact]
    public void A_manifest_that_declares_parts_only_is_refused_as_no_factory_declared_with_its_problem()
    {
        var directory = Stage("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-only");

        var selection = Types(PooledFactories.EmptyRegistry(TimeProvider.System)).FactoryAt("trigger-only", Path.Combine(directory, "PluginWithTrigger.dll"));

        selection.Should().Be(new PooledTypeSelection.Refused(
            "no_factory_declared",
            Reeve.Infrastructure.Plugins.Catalogue.NativePluginRefusals.NoFactoryDeclaredProblem("trigger-only", "2.0.0")));
    }

    [Fact]
    public void A_packed_install_whose_assembly_sits_under_a_framework_directory_is_selected_through_the_manifest_of_its_version_directory()
    {
        var assemblyPath = PackedInstalls.Stage(root, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", "pool-fixture");

        var selection = Types(PooledFactories.EmptyRegistry(TimeProvider.System)).FactoryAt("pool-fixture", assemblyPath);

        var selected = selection.Should().BeOfType<PooledTypeSelection.Selected>().Subject;
        selected.Version.Should().Be("1.0.1");
        ((PooledPluginFactory)selected.Factory).AssemblyPath.Should().Be(assemblyPath);
    }

    [Fact]
    public void An_assembly_outside_every_plugin_root_is_refused_even_when_a_directory_above_it_holds_a_manifest()
    {
        var outer = NewDirectory();
        var pluginsRoot = Path.Combine(outer, "plugins");
        var assemblyPath = PackedInstalls.Stage(pluginsRoot, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", "pool-fixture");
        var outside = Path.Combine(outer, "elsewhere", "Orphan.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.Copy(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(assemblyPath))!, "reeve-plugin.json"), Path.Combine(outer, "reeve-plugin.json"));

        var selection = PooledFactories.TypesOver(
                replicas, Calls(), new PooledBindings(), TimeProvider.System, PooledFactories.EmptyRegistry(TimeProvider.System),
                new PluginsOptions { PluginsDirectory = pluginsRoot })
            .FactoryAt("pool-fixture", outside);

        selection.Should().BeOfType<PooledTypeSelection.Refused>().Which.Code.Should().Be("manifest_missing");
    }

    [Fact]
    public void A_manifest_nested_inside_a_version_directory_does_not_replace_the_manifest_the_scan_accepts()
    {
        var assemblyPath = PackedInstalls.Stage(root, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", "pool-fixture");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(assemblyPath)!, "reeve-plugin.json"),
            """{"pluginTypeId":"pool-fixture","version":"9.9.9","dllAssetName":"PluginForPool.dll"}""");

        var selection = Types(PooledFactories.EmptyRegistry(TimeProvider.System)).FactoryAt("pool-fixture", assemblyPath);

        selection.Should().BeOfType<PooledTypeSelection.Selected>().Which.Version.Should().Be("1.0.1");
    }

    [Fact]
    public void A_second_start_of_an_unchanged_assembly_does_not_verify_it_again()
    {
        var directory = Stage("PluginForPool", "PluginForPool.dll", "pool-fixture");
        var assemblyPath = Path.Combine(directory, "PluginForPool.dll");
        var catalogue = NativeCatalogues.Over(new PluginsOptions { PluginsDirectory = root });
        var types = TypesOver(catalogue);

        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();

        catalogue.StartVerifications.Should().Be(1);
    }

    [Fact]
    public void A_rewritten_assembly_is_verified_again_on_the_next_start()
    {
        var directory = Stage("PluginForPool", "PluginForPool.dll", "pool-fixture");
        var assemblyPath = Path.Combine(directory, "PluginForPool.dll");
        File.SetLastWriteTimeUtc(assemblyPath, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var catalogue = NativeCatalogues.Over(new PluginsOptions { PluginsDirectory = root });
        var types = TypesOver(catalogue);
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();

        Replace(assemblyPath, [.. File.ReadAllBytes(assemblyPath), .. "trailing bytes"u8], new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc));
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();

        catalogue.StartVerifications.Should().Be(2);
    }

    [Fact]
    public void A_refusal_of_an_unchanged_assembly_is_kept_and_a_replaced_assembly_is_judged_again()
    {
        var directory = Stage("PluginForPool", "PluginForPool.dll", "pool-fixture");
        var assemblyPath = Path.Combine(directory, "PluginForPool.dll");
        var good = File.ReadAllBytes(assemblyPath);
        Replace(assemblyPath, "not an assembly"u8.ToArray(), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var catalogue = NativeCatalogues.Over(new PluginsOptions { PluginsDirectory = root });
        var types = TypesOver(catalogue);

        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Refused>().Which.Code.Should().Be("not_a_managed_assembly");
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Refused>();
        catalogue.StartVerifications.Should().Be(1);

        Replace(assemblyPath, good, new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc));
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();
        catalogue.StartVerifications.Should().Be(2);
    }

    [Fact]
    public void Without_RequireSignature_a_start_reads_no_signing_information_and_hot_registration_still_does()
    {
        var directory = Stage("PluginForPool", "PluginForPool.dll", "pool-fixture");
        var assemblyPath = Path.Combine(directory, "PluginForPool.dll");
        var scopes = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        var options = new PluginsOptions { PluginsDirectory = root };
        var catalogue = NativeCatalogues.Over(options, scopes);
        var manifest = catalogue.ReadOwning(assemblyPath)!;
        var entry = ((NativeEntryReading.Found)catalogue.Read(manifest)).Entry;

        catalogue.VerifyForStart(manifest, entry).Should().BeNull();
        scopes.DidNotReceiveWithAnyArgs().CreateScope();

        catalogue.VerifyForRegistration(manifest, entry).Should().BeNull();
        scopes.ReceivedWithAnyArgs().CreateScope();
    }

    [Fact]
    public void Under_RequireSignature_two_starts_of_an_unchanged_signed_assembly_verify_it_once()
    {
        var assemblyPath = Path.Combine(Stage("PluginForPool", "PluginForPool.dll", "pool-fixture"), "PluginForPool.dll");
        var catalogue = SignedCatalogue(assemblyPath, out _, out _);
        var types = TypesOver(catalogue);

        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();

        catalogue.StartVerifications.Should().Be(1);
    }

    [Fact]
    public async Task A_trusted_key_change_on_this_replica_or_a_peer_makes_the_next_start_verify_again()
    {
        var assemblyPath = Path.Combine(Stage("PluginForPool", "PluginForPool.dll", "pool-fixture"), "PluginForPool.dll");
        var catalogue = SignedCatalogue(assemblyPath, out var signal, out var bus);
        var types = TypesOver(catalogue);
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();
        catalogue.StartVerifications.Should().Be(1);

        signal.Request();
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();
        catalogue.StartVerifications.Should().Be(2, "a trust or a revoke on this replica drops the verdicts");

        await bus.DeliverAsync(Reeve.Application.Abstractions.ClusterChannels.TrustedKeysRevalidationRequested, new Reeve.Application.Abstractions.ClusterSignal());
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();
        catalogue.StartVerifications.Should().Be(3, "the wake of a peer drops the verdicts");

        signal.KeysChanged();
        types.FactoryAt("pool-fixture", assemblyPath).Should().BeOfType<PooledTypeSelection.Selected>();
        catalogue.StartVerifications.Should().Be(4, "a managed list's reload drops the verdicts");
    }

    [Fact]
    public void A_disposed_catalogue_no_longer_listens_for_key_changes()
    {
        var assemblyPath = Path.Combine(Stage("PluginForPool", "PluginForPool.dll", "pool-fixture"), "PluginForPool.dll");
        var catalogue = SignedCatalogue(assemblyPath, out var signal, out var bus);

        catalogue.Dispose();

        bus.HandlerCount(Reeve.Application.Abstractions.ClusterChannels.TrustedKeysRevalidationRequested).Should().Be(0);
        signal.KeysChanged();
    }

    private NativePluginCatalogue SignedCatalogue(
        string assemblyPath, out TrustedKeysRevalidationSignal signal, out Reeve.Infrastructure.Tests.Cluster.FakeClusterBus bus)
    {
        bus = new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus();
        signal = new TrustedKeysRevalidationSignal(TimeProvider.System, bus);
        return NativeCatalogues.Over(
            new PluginsOptions { PluginsDirectory = root, RequireSignature = true },
            SignedRecords(assemblyPath, "pool-fixture", "2.0.0")).ForgetStartVerdictsOnKeyChange(signal);
    }

    private static Microsoft.Extensions.DependencyInjection.IServiceScopeFactory SignedRecords(string assemblyPath, string pluginTypeId, string version)
    {
        var scopes = EmptyInstallRecords.Scopes(pluginTypeId, version, Guid.NewGuid());
        var build = Reeve.Application.Versioning.PluginBuildDigest.Compute(Path.GetDirectoryName(assemblyPath)!, Path.GetFileName(assemblyPath));
        using var key = NSec.Cryptography.Key.Create(
            NSec.Cryptography.SignatureAlgorithm.Ed25519,
            new NSec.Cryptography.KeyCreationParameters { ExportPolicy = NSec.Cryptography.KeyExportPolicies.AllowPlaintextExport });
        var publicKey = Convert.ToBase64String(key.PublicKey.Export(NSec.Cryptography.KeyBlobFormat.RawPublicKey));
        var signature = Convert.ToBase64String(NSec.Cryptography.SignatureAlgorithm.Ed25519.Sign(
            key, Reeve.Application.Versioning.PluginBuildDigest.Payload(build.Digest)));
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
        var installation = db.PluginInstallations.Single();
        installation.SetSignature(Reeve.Domain.Entities.SignatureStatus.Verified, publicKey);
        installation.SetArtifactSnapshot(
            new string('a', 64),
            $$"""{"pluginTypeId":"{{pluginTypeId}}","version":"{{version}}","dllAssetName":"PluginForPool.dll","signature":"{{signature}}"}""");
        db.SaveChanges();
        return scopes;
    }

    private static void Replace(string path, byte[] content, DateTime lastWriteUtc)
    {
        var staged = path + ".replacement";
        File.WriteAllBytes(staged, content);
        File.SetLastWriteTimeUtc(staged, lastWriteUtc);
        File.Move(staged, path, overwrite: true);
    }

    private PooledPluginTypes TypesOver(NativePluginCatalogue catalogue) =>
        new(PooledFactories.EmptyRegistry(TimeProvider.System), catalogue,
            PooledFactories.FactoriesOver(replicas, Calls(), new PooledBindings(), TimeProvider.System));

    private PoolCalls Calls() => new(() => replicas);

    private PooledPluginTypes Types(PluginRegistry registry) =>
        PooledFactories.TypesOver(replicas, Calls(), new PooledBindings(), TimeProvider.System, registry, new PluginsOptions { PluginsDirectory = root });

    private string NewDirectory()
    {
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private string Stage(string fixture, string entryDll, string pluginTypeId)
    {
        var built = Path.GetDirectoryName(PoolFixtureAssemblies.PathOf(fixture))!;
        var directory = NewDirectory();
        foreach (var file in Directory.GetFiles(built))
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        DeclaredManifests.Write(directory, Path.Combine(directory, entryDll), pluginTypeId, "2.0.0");
        return directory;
    }
}
