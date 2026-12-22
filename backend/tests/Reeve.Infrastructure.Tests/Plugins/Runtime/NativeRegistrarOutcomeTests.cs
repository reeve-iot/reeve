using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class NativeRegistrarOutcomeTests : IDisposable
{
    private const string Version = "2.0.0";
    private const string FixtureTypeId = "lazy-dependency";
    private const string FixtureDll = "PluginWithLazyDependency.dll";
    private const string SchemaTypeId = "config-schema-fixture";
    private const string SchemaDll = "Reeve.Plugins.ConfigSchemaFixture.dll";
    private const string MatcherTypeId = "discovery-matcher-fixture";
    private const string MatcherDll = "PluginWithDiscoveryMatcher.dll";

    private readonly List<string> _dirs = [];
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
    private readonly PluginRuntimeRecords _records;
    private FakeTargetableTypes _targetable = new();
    private readonly Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.FakeAssemblyPaths _paths = new();

    public NativeRegistrarOutcomeTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        _records = new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(false, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task A_registration_is_ok_at_the_version_the_caller_passed_and_records_nothing()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Ok(Version));
        outcome.Call.Should().Be(new ActivationCall(
            CallKind.Registration, new FaultSubject.Registration(FixtureTypeId), new CallResult.Ok(Version)));
        _records.Occurrences.ForType(FixtureTypeId).Should().BeEmpty();
    }

    public static TheoryData<string?, ActivationRemedy> FloorsAndRemedies()
    {
        var sdk = Reeve.Application.Versioning.LoadedSdkVersion.Current;
        return new TheoryData<string?, ActivationRemedy>
        {
            { $"{sdk.Major}.{sdk.Minor + 1}.0", ActivationRemedy.UpgradeHost },
            { $"{sdk.Major + 1}.0.0", ActivationRemedy.UpgradeHost },
            { $"{sdk.Major - 1}.9.0", ActivationRemedy.ReplaceArtifact },
            { null, ActivationRemedy.ReplaceArtifact },
            { $"{sdk.Major}.0.0", ActivationRemedy.None },
        };
    }

    [Theory]
    [MemberData(nameof(FloorsAndRemedies))]
    public async Task A_hot_install_whose_floor_the_host_misses_is_classified_by_whether_a_host_upgrade_cures_it(
        string? floor, ActivationRemedy expected)
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var manifestPath = Path.Combine(dir, InstalledPluginManifest.FileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        if (floor is null)
            manifest.Remove("minSdkVersion");
        else
            manifest["minSdkVersion"] = floor;
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().Be(expected == ActivationRemedy.None);
        outcome.UpgradeHostCures.Should().Be(expected == ActivationRemedy.UpgradeHost);
        ActivationRemedyFunction.Classify(
            ActivationOutcome.Ran(Version, [outcome.Call], hostFailure: null, stopping: false), partsAfterRestart: null)
            .Remedy.Should().Be(expected);
    }

    [Fact]
    public async Task A_hot_install_registers_a_pooled_factory_and_its_parts_without_loading_code()
    {
        var dir = StageFixture("PluginForPool", "PluginForPool.dll", "pool-fixture");
        var uniqueDll = $"PluginForPool.{Guid.NewGuid():N}.dll";
        File.Move(Path.Combine(dir, "PluginForPool.dll"), Path.Combine(dir, uniqueDll));
        var manifestPath = Path.Combine(dir, InstalledPluginManifest.FileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["dllAssetName"] = uniqueDll;
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.Result.Should().Be(new CallResult.Ok(Version));
        var registered = _registry.FindRegistered("pool-fixture")!;
        var factory = registered.Factory.Should().BeOfType<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactory>().Subject;
        registered.Version.Should().Be(Version);
        factory.AssemblyPath.Should().Be(Path.Combine(dir, uniqueDll));
        factory.Declared.Parts.Blocks.Should().NotBeEmpty();
        outcome.Blocks.Should().NotBeNull("the declared blocks are prepared from the manifest");
        System.Runtime.Loader.AssemblyLoadContext.All.SelectMany(context => context.Assemblies)
            .Where(assembly => !assembly.IsDynamic)
            .Select(assembly => assembly.Location)
            .Should().NotContain(Path.Combine(dir, uniqueDll), "registering reads the manifest and loads no plugin code");
    }

    [Fact]
    public async Task A_hot_install_of_a_manifest_without_a_declaration_is_declined_and_repeats_on_boot()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var manifestPath = Path.Combine(dir, InstalledPluginManifest.FileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest.Remove(Reeve.PluginPackaging.Declarations.PluginDeclarationSchema.Member);
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.DeclineReason.Should().Be("declaration_missing");
        outcome.Result.Should().Be(new CallResult.Failed("declaration_missing", Version) { RepeatsOnBoot = true });
        _registry.IsLoaded(FixtureTypeId).Should().BeFalse();
        SingleOccurrence(FixtureTypeId).LatestReason.Should().StartWith("declaration_missing: ").And.Contain("Update it");
    }

    [Fact]
    public async Task A_manifest_whose_declaration_the_rules_refuse_is_declined_at_the_version_and_repeats_on_boot()
    {
        var dir = StageFixture(
            "PluginWithLazyDependency", FixtureDll, FixtureTypeId,
            adjust: descriptor => descriptor with { Factory = descriptor.Factory! with { RequestedHosts = ["broker.local"], RequestedPermissions = [] } });

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("invalid_declaration", Version) { RepeatsOnBoot = true });
        _registry.IsLoaded(FixtureTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_hot_install_whose_signature_is_rejected_under_RequireSignature_is_declined_and_repeats_on_boot()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var databaseName = "installation-records-" + Guid.NewGuid().ToString("N");
        var scopes = new ServiceCollection()
            .AddDbContext<Reeve.Infrastructure.Persistence.ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName))
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        await RecordInstallationSignedWrongAsync(scopes, dir);

        var outcome = await Registrar(catalogue: Pools.Pooled.NativeCatalogues.Over(new PluginsOptions { RequireSignature = true }, scopes))
            .RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.Result.Should().Be(CallResult.Failed.Refusal("signature_rejected", Version, repeatsOnBoot: true));
        _registry.IsLoaded(FixtureTypeId).Should().BeFalse();
        SingleOccurrence(FixtureTypeId).LatestReason.Should().StartWith("signature_rejected: ");
    }

    [Fact]
    public async Task A_hot_install_under_RequireSignature_whose_installation_record_cannot_be_read_is_declined_at_no_version()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var noDatabase = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var outcome = await Registrar(catalogue: Pools.Pooled.NativeCatalogues.Over(new PluginsOptions { RequireSignature = true }, noDatabase))
            .RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(CallResult.Failed.Refusal("signing_info_unavailable", null, repeatsOnBoot: false));
        _registry.IsLoaded(FixtureTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_hot_install_with_no_installation_record_registers_under_RequireSignature()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);

        var outcome = await Registrar(catalogue: Pools.Pooled.NativeCatalogues.Over(new PluginsOptions { RequireSignature = true }))
            .RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Ok(Version));
    }

    [Fact]
    public async Task A_hot_install_whose_entry_dll_is_not_a_managed_assembly_is_declined_and_repeats_on_boot()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var garbage = $"Garbage.{Guid.NewGuid():N}.dll";
        File.WriteAllText(Path.Combine(dir, garbage), "not a managed assembly");
        var manifestPath = Path.Combine(dir, InstalledPluginManifest.FileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["dllAssetName"] = garbage;
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.Result.Should().Be(CallResult.Failed.Refusal("not_a_managed_assembly", Version, repeatsOnBoot: true));
        _registry.IsLoaded(FixtureTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_entry_dll_fails_at_no_version()
    {
        var dir = NewDir();
        WriteManifest(dir, "missing-dll", "Absent.dll", describable: false);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("entry_dll_missing", null) { RepeatsOnBoot = true });
        SingleOccurrence("missing-dll").Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task An_installed_manifest_that_still_lists_mqtt_outbound_registers()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId,
            """, "permissions": ["mqtt.outbound"], "hosts": ["broker.local"]""");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Ok(Version));
        _registry.Find(FixtureTypeId).Should().NotBeNull();
    }

    [Fact]
    public async Task A_targetable_type_whose_artifact_exports_no_factory_is_a_kind_change_at_the_version()
    {
        var dir = StageFixture("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-now");
        _targetable = new FakeTargetableTypes("blocks-now");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
        SingleOccurrence("blocks-now").Key.Should().Be(new OccurrenceKey(
            "replica-a", SingleOccurrence("blocks-now").Key.Incarnation, new FaultSubject.Registration("blocks-now"), Version));
    }

    [Fact]
    public async Task The_rows_decide_a_kind_change_not_a_copy_read_earlier()
    {
        var dir = StageFixture("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-now");
        _records.ReplaceTargetable([]);
        _targetable = new FakeTargetableTypes("blocks-now");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task A_kind_change_whose_rows_cannot_be_read_is_a_fault_that_blames_no_version()
    {
        var dir = StageFixture("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-now");
        _targetable = FakeTargetableTypes.Unreadable();

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("could not read whether the type has instances", null));
        _records.Occurrences.ForType("blocks-now").Should().ContainSingle().Which.Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_type_without_instances_whose_artifact_exports_no_factory_is_not_applicable_and_records_nothing()
    {
        var dir = StageFixture("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-only");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.NotApplicable());
        _records.Occurrences.ForType("blocks-only").Should().BeEmpty();
        _registry.IsInstanceless("blocks-only", Version).Should().BeTrue(
            "the native registrar must publish the version-scoped kind used by config and options flow resolution");
    }

    [Theory]
    [InlineData("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-only", "blocks-only.counting")]
    [InlineData("PluginWithLazyDependency", FixtureDll, FixtureTypeId, "lazy-dependency-block")]
    public async Task A_declared_trigger_type_is_named_in_one_warning_and_the_other_parts_register(
        string fixture, string entryDll, string typeId, string blockTypeId)
    {
        var dir = StageFixture(fixture, entryDll, typeId, adjust: descriptor => descriptor with
        {
            Parts = descriptor.Parts with { Triggers = [new TriggerTypeDescriptor("fixture.trigger", "Fixture", "Fixture", [], [])] },
        });
        var log = new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.RecordingLog<NativeRegistrar>();
        var blocks = new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true);

        var outcome = await Registrar(log: log, blocks: blocks).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);
        await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        blocks.OwnedBy(typeId).Select(block => block.BlockTypeId).Should().Contain(blockTypeId);
        log.At(Microsoft.Extensions.Logging.LogLevel.Warning).Should().ContainSingle()
            .Which.Should().ContainAll(typeId, Version, "fixture.trigger");
    }

    [Fact]
    public async Task A_plugin_that_declares_no_trigger_type_registers_without_a_warning()
    {
        var dir = StageFixture("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-only");
        var log = new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.RecordingLog<NativeRegistrar>();

        await Registrar(log: log).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        log.At(Microsoft.Extensions.Logging.LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_declined_native_registration_keeps_an_existing_instanceless_mark()
    {
        var dir = StageFixture("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", "blocks-now");
        _targetable = new FakeTargetableTypes("blocks-now");
        _registry.MarkInstanceless("blocks-now", "1.0.0");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
        _registry.IsInstanceless("blocks-now", "1.0.0").Should().BeTrue();
        _registry.IsInstanceless("blocks-now", Version).Should().BeFalse();
    }

    [Fact]
    public async Task A_gate_decline_keeps_an_existing_instanceless_mark()
    {
        var dir = NewDir();
        WriteManifest(dir, "blocks-now", "Missing.dll", describable: false);
        _registry.MarkInstanceless("blocks-now", "1.0.0");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().BeOfType<CallResult.Failed>();
        _registry.IsInstanceless("blocks-now", "1.0.0").Should().BeTrue();
    }

    [Fact]
    public async Task A_factory_registration_clears_the_mark_for_its_type()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        _registry.MarkInstanceless(FixtureTypeId, "1.0.0");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        _registry.IsInstanceless(FixtureTypeId, "1.0.0").Should().BeFalse();
    }

    [Fact]
    public async Task A_hot_native_registration_only_type_resolves_as_not_found_when_a_flow_is_started()
    {
        const string typeId = "blocks-only";
        var dir = StageFixture("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", typeId);
        var registration = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);
        registration.Result.Should().BeOfType<CallResult.NotApplicable>();

        var installs = new FakePluginInstallationRecords();
        installs.Add(typeId, Version);
        var applier = Substitute.For<IPluginInstallApplier>();
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(ActivationOutcome.Ran(Version, [], null, stopping: false));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var options = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        options.CurrentValue.Returns(new PluginsOptions { TypeCatchUpTimeout = TimeSpan.FromSeconds(30) });
        using var resolver = new InstalledPluginTypeResolver(
            _registry, applier, installs, identity, options, NullLogger<InstalledPluginTypeResolver>.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            updateProbe: Substitute.For<Reeve.Infrastructure.Plugins.Cluster.IPluginTypeUpdateProbe>());

        var startFlowTypeResolution = () => resolver.ResolveAsync(typeId, CancellationToken.None);
        await startFlowTypeResolution.Should().ThrowAsync<PluginTypeNotFoundException>(
            "NativeRegistrar's mark must make flow start a client error instead of the resolver's 503/not-loaded path");
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_reserved_type_id_fails_at_no_version()
    {
        var dir = NewDir();
        WriteManifest(dir, "instances", "Reeve.Plugins.Dropped.dll", describable: false);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("reserved_plugin_type_id", null) { RepeatsOnBoot = true });
        SingleOccurrence("instances").Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_missing_manifest_fails_at_no_version()
    {
        var outcome = await Registrar().RegisterFromDirectoryAsync(NewDir(), Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("manifest_missing", null));
    }

    [Fact]
    public void An_unreadable_dll_is_not_a_signature_verdict()
    {
        var missing = Path.Combine(NewDir(), "absent.dll");

        var result = PluginSignatureVerifier.Verify(
            missing, "{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\"}", Convert.ToBase64String(new byte[3309]), null,
            [new SigningKeyCandidate(Convert.ToBase64String(new byte[1952]), null)]);

        result.Reason.Should().Be(PluginSignatureVerifier.ArtifactUnreadable);
    }

    [Fact]
    public async Task A_first_install_with_discovery_matchers_puts_them_in_the_index_with_nothing_pending()
    {
        var dir = StageFixture("PluginWithDiscoveryMatcher", MatcherDll, MatcherTypeId);

        var outcome = await Registrar(new NativeBootLedger()).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        _registry.MatcherIndex.Match(FixtureCandidate()).Should().Be(MatcherTypeId);
    }

    [Fact]
    public async Task An_update_replaces_the_matchers_of_the_previous_version()
    {
        RegisterPreviousVersionWithMatcher(MatcherTypeId);
        var dir = StageFixture("PluginWithDiscoveryMatcher", MatcherDll, MatcherTypeId);

        var outcome = await Registrar(new NativeBootLedger()).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        _registry.MatcherIndex.Match(FixtureCandidate()).Should().Be(MatcherTypeId);
        _registry.MatcherIndex.Match(PreviousVersionCandidate()).Should().BeNull();
    }

    [Fact]
    public async Task An_update_that_drops_its_matchers_leaves_none_of_the_previous_version()
    {
        RegisterPreviousVersionWithMatcher(SchemaTypeId);
        var dir = StageFixture("PluginWithConfigSchema", SchemaDll, SchemaTypeId);

        var outcome = await Registrar(new NativeBootLedger()).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        _registry.MatcherIndex.HasMatchersFor(SchemaTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_superseded_registration_keeps_the_matchers_of_the_previous_version()
    {
        RegisterPreviousVersionWithMatcher(MatcherTypeId);
        var dir = StageFixture("PluginWithDiscoveryMatcher", MatcherDll, MatcherTypeId);

        var outcome = await Registrar(new NativeBootLedger()).RegisterFromDirectoryAsync(dir, Version, _ => false, CancellationToken.None);

        outcome.Result.Should().BeOfType<CallResult.Cancelled>();
        _registry.MatcherIndex.Match(PreviousVersionCandidate()).Should().Be(MatcherTypeId);
        _registry.MatcherIndex.Match(FixtureCandidate()).Should().BeNull();
    }

    private static async Task RecordInstallationSignedWrongAsync(IServiceScopeFactory scopes, string dir)
    {
        var manifest = InstalledPluginManifest.TryRead(dir)!;
        using var key = new Reeve.Infrastructure.Tests.Plugins.MlDsaTestKey();
        var publicKey = key.PublicKeyBase64;
        var wrongSignature = key.SignPayload(System.Text.Encoding.UTF8.GetBytes("not the hash of the entry assembly"));
        var installation = new Reeve.Domain.Entities.PluginInstallation(
            Guid.NewGuid(), manifest.PluginTypeId, Version, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetSignature(Reeve.Domain.Entities.SignatureStatus.Verified, publicKey);
        installation.SetArtifactSnapshot(
            new string('a', 64),
            $$"""{"pluginTypeId":"{{manifest.PluginTypeId}}","version":"{{Version}}","minSdkVersion":"1.0.0","dllAssetName":"{{manifest.DllAssetName}}","signature":"{{wrongSignature}}"}""");
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
        db.PluginInstallations.Add(installation);
        await db.SaveChangesAsync();
    }

    private NativeRegistrar Registrar(
        NativeBootLedger? ledger = null, Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue? catalogue = null,
        Microsoft.Extensions.Logging.ILogger<NativeRegistrar>? log = null, Reeve.Infrastructure.Automations.WorkflowBlockRegistry? blocks = null) =>
        new(
            catalogue ?? Pools.Pooled.NativeCatalogues.Over(new PluginsOptions()), Pools.Pooled.NativeCatalogues.InertFactories(),
            _registry,
            log ?? NullLogger<NativeRegistrar>.Instance,
            _targetable,
            _records,
            ledger ?? new NativeBootLedger(),
            blocks ?? new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true),
            new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots(),
            pooledParts: PooledParts(ledger, blocks),
            verification: Reeve.Tests.Shared.InertTypeVerification.Instance);

    private Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar PooledParts(
        NativeBootLedger? ledger, Reeve.Infrastructure.Automations.WorkflowBlockRegistry? blocks) =>
        Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.RegistrarOver(
            _paths, blocks ?? new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true), ledger ?? new NativeBootLedger(), _records,
            new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots());

    private FaultOccurrences SingleOccurrence(string pluginTypeId) =>
        _records.Occurrences.ForType(pluginTypeId).Should().ContainSingle().Subject;

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "native-registrar-outcome-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private string StageFixture(
        string fixture, string entryDll, string pluginTypeId, string permissions = "", bool describable = true,
        Func<Reeve.PluginPackaging.Declarations.PluginTypeDescriptor, Reeve.PluginPackaging.Declarations.PluginTypeDescriptor>? adjust = null)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var built = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(built).Should().BeTrue($"the fixture must be built at {built}");

        var dir = NewDir();
        foreach (var file in Directory.GetFiles(built))
        {
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);
        }

        WriteManifest(dir, pluginTypeId, entryDll, permissions, describable, adjust);
        return dir;
    }

    private static Reeve.PluginAbstractions.Discovery.DiscoveredCandidate FixtureCandidate() =>
        new("mdns", "fixture", null, new Dictionary<string, object?> { ["service"] = "_fixture._tcp" });

    private static Reeve.PluginAbstractions.Discovery.DiscoveredCandidate PreviousVersionCandidate() =>
        new("mdns", "previous", null, new Dictionary<string, object?> { ["service"] = "_previous._tcp" });

    private void RegisterPreviousVersionWithMatcher(string pluginTypeId)
    {
        var previous = Substitute.For<IPluginFactory>();
        previous.PluginTypeId.Returns(pluginTypeId);
        _registry.Register(previous, "1.0.0",
            [new DiscoveryMatcher(pluginTypeId, "mdns", new Dictionary<string, string> { ["service"] = "_previous._tcp" }, null)]);
    }

    private void WriteManifest(
        string dir, string pluginTypeId, string entryDll, string permissions = "", bool describable = true,
        Func<Reeve.PluginPackaging.Declarations.PluginTypeDescriptor, Reeve.PluginPackaging.Declarations.PluginTypeDescriptor>? adjust = null)
    {
        _paths.Select(pluginTypeId, new PluginAssemblyPathSelection.Resolved(
            Path.GetFullPath(Path.Combine(dir, entryDll)), Version, false));
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{Version}}",
              "displayName": "{{pluginTypeId}}",
              "minSdkVersion": "1.0.0",
              "dllAssetName": "{{entryDll}}"{{permissions}}
            }
            """);
        var manifestPath = Path.Combine(dir, InstalledPluginManifest.FileName);
        if (describable)
            Reeve.Tests.Shared.DeclaredManifests.Declare(manifestPath, adjust);
        else
            Reeve.Tests.Shared.DeclaredManifests.DeclareEmpty(manifestPath);
    }
}
