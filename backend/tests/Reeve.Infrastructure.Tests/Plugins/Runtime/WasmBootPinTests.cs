using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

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
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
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
                _registeredParents.Add(Path.GetFileName(Path.GetDirectoryName(manifest.DirectoryPath)!));
                return Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.HttpEndpoint, manifest.PluginTypeId, null));
            });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Without_an_installation_row_boot_loads_the_highest_on_disk_at_no_version()
    {
        Install(TypeId, "1.0.0");
        Install(TypeId, "2.0.0");

        await Activator(EmptyInstallRecords.Scopes()).ActivateAsync(CancellationToken.None);

        _registered.Should().Equal(("2.0.0", (string?)null));
        _records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_pin_read_fails_the_boot_and_registers_nothing()
    {
        Install(TypeId, "1.0.0");
        Install(TypeId, "2.0.0");

        var act = () => Activator(PinReadThrows()).ActivateAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<PluginRecordsUnreadableException>()).WithInnerException<TimeoutException>();
        _registered.Should().BeEmpty("the highest version on disk is a guess about which one was installed");
    }

    [Fact]
    public async Task The_hosted_service_lets_an_unreadable_record_table_fail_the_boot()
    {
        Install(TypeId, "1.0.0");
        var scopes = PinReadThrows();
        var service = new PluginHostedService(
            Substitute.For<IPluginInstanceManager>(), _registry, Activator(scopes),
            new PluginArtifactBootReconciler(scopes, Substitute.For<IPluginArtifactRePull>(), NullLogger<PluginArtifactBootReconciler>.Instance),
            new PluginOrphanArtifactBootReporter(
                new Reeve.Tests.Shared.Fakes.FakePluginInstallationRecords(), Options.Create(new PluginsOptions { PluginsDirectory = _root }),
                NullLogger<PluginOrphanArtifactBootReporter>.Instance),
            scopes, new TablePluginInstanceRowStore(scopes), new Reeve.Application.Bootstrap.SafeModeState(false, null), new PluginStartupState(),
            new Reeve.Infrastructure.Tests.Cluster.Mutex.FakePhase(Reeve.Cluster.ReplicaPhase.Serving), TimeProvider.System, NullLogger<PluginHostedService>.Instance);

        var act = () => service.StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<PluginRecordsUnreadableException>("the other bus-less boot steps may log and go on, but a guess about versions may not");
        _registered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_pin_read_in_the_reconcile_registers_nothing_and_does_not_throw()
    {
        Install(TypeId, "1.0.0");
        Install(TypeId, "2.0.0");

        var healed = await Activator(PinReadThrows()).ReconcileMissingAsync(CancellationToken.None);

        healed.Should().Be(0);
        _registered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_with_no_record_in_a_separate_install_root_is_refused()
    {
        Install(TypeId, "1.0.0");
        Install(TypeId, "2.0.0");

        await Activator(EmptyInstallRecords.Scopes(), separateInstallRoot: true).ActivateAsync(CancellationToken.None);

        _registered.Should().BeEmpty();
        _records.Occurrences.ForType(TypeId).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Boot_registers_the_directory_of_the_recorded_installation_when_another_installation_holds_the_same_version(bool recordedCreatedFirst)
    {
        var recorded = Guid.NewGuid();
        if (recordedCreatedFirst)
            Install(TypeId, "1.0.0", recorded.ToString("D"));
        foreach (var _ in Enumerable.Range(0, 8))
            Install(TypeId, "1.0.0", Guid.NewGuid().ToString("D"));
        if (!recordedCreatedFirst)
            Install(TypeId, "1.0.0", recorded.ToString("D"));

        await Activator(EmptyInstallRecords.Scopes(TypeId, "1.0.0", recorded)).ActivateAsync(CancellationToken.None);

        _registered.Should().Equal(("1.0.0", (string?)"1.0.0"));
        _registeredParents.Should().Equal(recorded.ToString("D"));
    }

    private readonly List<string> _registeredParents = [];

    private void Install(string pluginTypeId, string version, string? installation = null)
    {
        var dir = Path.Combine(_root, installation ?? RepositoryId.ToString("D") + "-" + pluginTypeId, version);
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

    private static IServiceScopeFactory PinReadThrows()
    {
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => throw new TimeoutException("database unreachable"));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private WasmBootRegistrationActivator Activator(IServiceScopeFactory scopes, bool separateInstallRoot = false) =>
        new(
            _registrar,
            _registry,
            Options.Create(separateInstallRoot
                ? new PluginsOptions { PluginsDirectory = _root + "-image", CustomPluginsDirectory = _root }
                : new PluginsOptions { PluginsDirectory = _root }),
            NullLogger<WasmBootRegistrationActivator>.Instance,
            scopes,
            _records);
}
