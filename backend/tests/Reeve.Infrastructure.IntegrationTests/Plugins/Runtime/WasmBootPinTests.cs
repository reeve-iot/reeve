using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class WasmBootPinTests : IDisposable
{
    private const string TypeId = "wasm-pinned";
    private static readonly Guid RepositoryId = Guid.Parse("22222222-3333-4444-5555-666666666666");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-wasm-pin-" + Guid.NewGuid().ToString("N"));
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private readonly IWasmRegistrar _registrar = Substitute.For<IWasmRegistrar>();
    private readonly List<(string Directory, string? Version)> _registered = [];
    private readonly PluginRuntimeRecords _records;

    public WasmBootPinTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        _records = new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(false, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);

        _registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var manifest = call.Arg<InstalledPluginManifest>();
                _registered.Add((Path.GetFileName(manifest.DirectoryPath), call.ArgAt<string?>(1)));
                return Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.HttpEndpoint, manifest.PluginTypeId, null));
            });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Wasm_boot_loads_the_pinned_version_not_the_highest_on_disk()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Install(TypeId, "1.0.0");
        Install(TypeId, "2.0.0");

        await Activator(await Pins(db, (TypeId, "1.0.0"))).ActivateAsync(CancellationToken.None);

        _registered.Should().Equal(("1.0.0", "1.0.0"));
        _records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_pinned_version_registers_nothing_and_records_a_versionless_occurrence()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Install(TypeId, "1.0.0");

        var activator = Activator(await Pins(db, (TypeId, "3.0.0")));

        var scan = await activator.ActivateAsync(CancellationToken.None);
        _records.Occurrences.ForType(TypeId).Should().BeEmpty("the boot scan leaves an unmet pin to the pass after the artifact restore");
        await activator.RegisterAfterRestoreAsync(scan, CancellationToken.None);

        _registered.Should().BeEmpty();
        var occurrence = _records.Occurrences.ForType(TypeId).Should().ContainSingle().Subject;
        occurrence.Key.Subject.Should().Be(new FaultSubject.Registration(TypeId));
        occurrence.Key.Version.Should().BeNull();
        occurrence.LatestReason.Should().Be("the pinned version 3.0.0 is not on disk");
    }

    [Fact]
    public async Task A_pinned_version_the_boot_restores_is_registered_before_any_instance_starts()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Install(TypeId, "1.0.0");

        var boot = await BootAsync(db, (TypeId, "2.0.0"), () => Install(TypeId, "2.0.0"));

        boot.Should().Equal("restored 2.0.0", "registered 2.0.0", "started");
        _records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pinned_version_the_boot_could_not_restore_is_recorded_once_and_the_instances_still_start()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Install(TypeId, "1.0.0");

        var boot = await BootAsync(db, (TypeId, "2.0.0"), () => throw new InvalidOperationException("source unreachable"));

        boot.Should().Equal("started");
        _records.Occurrences.ForType(TypeId).Should().ContainSingle()
            .Which.LatestReason.Should().Be("the pinned version 2.0.0 is not on disk");
    }

    [Fact]
    public async Task A_type_whose_registration_failed_in_the_boot_scan_is_recorded_once_though_the_restore_ran()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Install(TypeId, "1.0.0");
        _registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("boom"));

        var boot = await BootAsync(db, (TypeId, "1.0.0"), () => { });

        boot.Should().Equal("registered 1.0.0", "restored 1.0.0", "started");
        _records.Occurrences.ForType(TypeId).Should().ContainSingle().Which.Count.Should().Be(1);
    }

    [Fact]
    public async Task An_unmet_pin_is_recorded_not_loaded_when_the_records_cannot_be_read_after_the_restore()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Install(TypeId, "1.0.0");
        var scan = await Activator(await Pins(db, (TypeId, "2.0.0"))).ActivateAsync(CancellationToken.None);
        var unreadable = Substitute.For<IServiceScopeFactory>();
        unreadable.CreateScope().Returns(_ => throw new InvalidOperationException("database down"));

        await Activator(unreadable).RegisterAfterRestoreAsync(scan, CancellationToken.None);

        _registered.Should().BeEmpty();
        _records.Occurrences.ForType(TypeId).Should().ContainSingle()
            .Which.LatestReason.Should().Be("the pinned version 2.0.0 is not on disk");
    }

    [Fact]
    public async Task A_pin_attaches_only_to_its_own_type()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Install(TypeId, "1.0.0");
        Install("wasm-other", "1.0.0");

        await Activator(await Pins(db, (TypeId, "1.0.0"))).ActivateAsync(CancellationToken.None);

        _registered.Should().BeEquivalentTo([("1.0.0", "1.0.0"), ("1.0.0", (string?)null)]);
    }

    [Fact]
    public async Task One_type_whose_registration_throws_does_not_stop_the_others()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Install("wasm-a", "1.0.0");
        Install("wasm-b", "1.0.0");
        _registrar.RegisterOrReplaceAsync(
                Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == "wasm-a"), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("boom"));

        await Activator(await Pins(db, ("wasm-a", "1.0.0"), ("wasm-b", "1.0.0"))).ActivateAsync(CancellationToken.None);

        _registered.Should().Equal(("1.0.0", "1.0.0"));
        var occurrence = _records.Occurrences.ForType("wasm-a").Should().ContainSingle().Subject;
        occurrence.Key.Version.Should().BeNull("a throw from the host's own registration path judges no artifact");
        occurrence.LatestReason.Should().Contain("boom");
    }

    private void Install(string pluginTypeId, string version)
    {
        var dir = Path.Combine(_root, RepositoryId.ToString("D") + "-" + pluginTypeId, version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{version}}",
              "displayName": "Wasm",
              "loader": "wasm",
              "moduleAssetName": "plugin.wasm",
              "abiVersion": "1.0.0",
              "permissions": [],
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D]);
    }

    private async Task<List<string>> BootAsync(ReeveDbContext db, (string TypeId, string Version) pin, Action restore)
    {
        var boot = new List<string>();
        _registrar.When(r => r.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(call => boot.Add("registered " + Path.GetFileName(call.Arg<InstalledPluginManifest>().DirectoryPath)));
        var pinnedInstanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(pinnedInstanceId, pin.TypeId, "Pinned", true, DateTimeOffset.UnixEpoch));
        var scopes = await Pins(db, pin);
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(RepositoryId, pin.Version, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            restore();
            boot.Add("restored " + pin.Version);
            return Task.FromResult(pin.Version);
        });
        var instances = Substitute.For<IPluginInstanceManager>();
        instances.StartInstanceAsync(pinnedInstanceId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            boot.Add("started");
            return Task.CompletedTask;
        });
        var options = Options.Create(new PluginsOptions { PluginsDirectory = _root });
        var startup = new PluginStartupState();
        var service = new PluginHostedService(
            instances, _registry,
            new WasmBootRegistrationActivator(_registrar, _registry, options, NullLogger<WasmBootRegistrationActivator>.Instance, scopes, _records),
            new PluginArtifactBootReconciler(scopes, rePull, NullLogger<PluginArtifactBootReconciler>.Instance),
            new PluginOrphanArtifactBootReporter(new EfPluginInstallationRecords(scopes), options, NullLogger<PluginOrphanArtifactBootReporter>.Instance),
            scopes, new TablePluginInstanceRowStore(scopes), new SafeModeState(false, null), startup,
            new Reeve.Infrastructure.IntegrationTests.Plugins.ServingReplicaPhase(), TimeProvider.System, NullLogger<PluginHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);
        return boot;
    }

    private static async Task<IServiceScopeFactory> Pins(ReeveDbContext db, params (string TypeId, string Version)[] pins)
    {
        foreach (var (typeId, version) in pins)
            db.PluginInstallations.Add(new PluginInstallation(RepositoryId, typeId, version, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return ScopeFactoryForTests.Handing(db);
    }

    private WasmBootRegistrationActivator Activator(IServiceScopeFactory scopes) =>
        new(
            _registrar,
            _registry,
            Options.Create(new PluginsOptions { PluginsDirectory = _root }),
            NullLogger<WasmBootRegistrationActivator>.Instance,
            scopes,
            _records);
}
