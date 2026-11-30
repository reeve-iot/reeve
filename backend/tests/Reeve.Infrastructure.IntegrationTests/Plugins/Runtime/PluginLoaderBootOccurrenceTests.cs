using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class PluginLoaderBootOccurrenceTests : IDisposable
{
    private const string Pin = "1.4.0";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-boot-occurrence-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_pinned_version_missing_from_disk_records_a_versionless_occurrence()
    {
        Install("PluginWithDuplicateId", "PluginWithDuplicateId.dll", "duplicate-id", directoryVersion: "1.0.0");

        var ledger = await BootAsync(("duplicate-id", "2.0.0"));

        ledger.Occurrences.Should().ContainSingle().Which.Should().Be(
            new BootOccurrence("duplicate-id", null, "the pinned version 2.0.0 is not on disk"));
    }

    [Fact]
    public async Task A_duplicate_type_id_records_an_occurrence_at_the_pin()
    {
        Install("PluginWithDuplicateId", "PluginWithDuplicateId.dll", "duplicate-id", directoryVersion: Pin);

        var ledger = await BootAsync(("duplicate-id", Pin));

        ledger.Occurrences.Should().ContainSingle().Which.Should().Be(
            new BootOccurrence("duplicate-id", Pin, "duplicate plugin type id"));
    }

    [Fact]
    public async Task A_missing_entry_dll_records_a_versionless_occurrence()
    {
        Install(null, "Absent.dll", "absent-dll", directoryVersion: Pin);

        var ledger = await BootAsync(("absent-dll", Pin));

        ledger.Occurrences.Should().ContainSingle().Which.Should().Be(new BootOccurrence("absent-dll", null, "entry_dll_missing"));
    }

    [Fact]
    public async Task An_entry_dll_that_is_not_an_assembly_records_an_occurrence_at_the_pin()
    {
        var dir = Install(null, "Garbage.dll", "garbage", directoryVersion: Pin);
        File.WriteAllBytes(Path.Combine(dir, "Garbage.dll"), [1, 2, 3, 4, 5, 6, 7, 8]);

        var ledger = await BootAsync(("garbage", Pin));

        ledger.Occurrences.Should().ContainSingle().Which.Should().Be(new BootOccurrence("garbage", Pin, "not_a_managed_assembly"));
    }

    [Fact]
    public async Task A_rejected_factory_records_an_occurrence_at_the_pin_and_is_not_a_missing_factory()
    {
        Install("PluginWithInvalidManifest", "PluginWithInvalidManifest.dll", "invalid-manifest", directoryVersion: Pin);

        var ledger = await BootAsync(("invalid-manifest", Pin));

        var occurrence = ledger.Occurrences.Should().ContainSingle().Subject;
        occurrence.PluginTypeId.Should().Be("invalid-manifest");
        occurrence.Version.Should().Be(Pin);
        occurrence.Reason.Should().StartWith("factory_rejected");
        ledger.TypesWithoutFactory.Should().BeEmpty();
    }

    [Fact]
    public async Task An_artifact_without_a_factory_is_noted_at_the_pin_without_an_occurrence()
    {
        Install("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-now", directoryVersion: Pin);

        var ledger = await BootAsync(("trigger-now", Pin));

        ledger.Occurrences.Should().BeEmpty();
        ledger.TypesWithoutFactory.Should().Contain("trigger-now", Pin);
    }

    [Fact]
    public async Task The_records_take_over_boot_occurrences_when_built()
    {
        Install(null, "Absent.dll", "absent-dll", directoryVersion: Pin);
        var ledger = await BootAsync(("absent-dll", Pin));

        var records = Records(ledger);

        var occurrence = records.Occurrences.ForType("absent-dll").Should().ContainSingle().Subject;
        occurrence.Key.Subject.Should().Be(new FaultSubject.Registration("absent-dll"));
        occurrence.Key.Version.Should().BeNull();
        occurrence.LatestReason.Should().Be("entry_dll_missing");
    }

    [Fact]
    public async Task A_type_with_instances_that_boot_found_without_a_factory_changed_kind_once()
    {
        Install("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-now", directoryVersion: Pin);
        var records = Records(await BootAsync(("trigger-now", Pin)));

        records.ReplaceTargetable(["trigger-now"]);
        records.ReplaceTargetable(["trigger-now"]);

        var occurrence = records.Occurrences.ForType("trigger-now").Should().ContainSingle().Subject;
        occurrence.Key.Version.Should().Be(Pin);
        occurrence.LatestReason.Should().Be("kind changed");
        occurrence.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_type_without_instances_that_boot_found_without_a_factory_is_out_of_scope()
    {
        Install("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-only", directoryVersion: Pin);
        var records = Records(await BootAsync(("trigger-only", Pin)));

        records.ReplaceTargetable(["some-other-type"]);

        records.Occurrences.ForType("trigger-only").Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_that_has_a_factory_again_by_the_time_instances_are_known_did_not_change_kind()
    {
        Install("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-now", directoryVersion: Pin);
        var registry = EmptyRegistry();
        var records = Records(await BootAsync(("trigger-now", Pin)), registry);
        registry.TryRegister(new StubFactory("trigger-now"), PluginFactoryOrigin.HotNativeInstall, "1.5.0").Should().BeTrue();

        records.ReplaceTargetable(["trigger-now"]);

        records.Occurrences.ForType("trigger-now").Should().BeEmpty();
    }

    private string Install(string? fixture, string entryDll, string pluginTypeId, string directoryVersion)
    {
        var dir = Path.Combine(_root, RepositoryId.ToString("D") + "-" + pluginTypeId, directoryVersion);
        Directory.CreateDirectory(dir);
        if (fixture is not null)
        {
#if DEBUG
            const string config = "Debug";
#else
            const string config = "Release";
#endif
            var built = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
            Directory.Exists(built).Should().BeTrue($"the fixture must be built at {built}");
            foreach (var dll in Directory.GetFiles(built, "*.dll"))
                File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);
        }

        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{directoryVersion}}",
              "displayName": "{{pluginTypeId}}",
              "dllAssetName": "{{entryDll}}",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        return dir;
    }

    private async Task<NativeBootLedger> BootAsync(params (string TypeId, string Version)[] pins)
    {
        var databaseName = "loader_occurrence_" + Guid.NewGuid().ToString("N");
        await using (var db = await TestDbContextFactory.CreateAsync(databaseName))
        {
            foreach (var (typeId, version) in pins)
                db.PluginInstallations.Add(new PluginInstallation(RepositoryId, typeId, version, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName))
            .UseTimescaleDb());

        var loader = new PluginLoader(
            NullLogger<PluginLoader>.Instance,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>()));
        var ledger = new NativeBootLedger();
        loader.Load(new[] { _root }, ledger);
        return ledger;
    }

    private static PluginRuntimeRecords Records(NativeBootLedger ledger, PluginRegistry? registry = null)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        return new PluginRuntimeRecords(
            registry ?? EmptyRegistry(), ledger, new SafeModeState(false, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private sealed class StubFactory(string id) : IPluginFactory
    {
        public string PluginTypeId { get; } = id;
        public string DisplayName => PluginTypeId;
        public string Description => string.Empty;
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
    }
}
