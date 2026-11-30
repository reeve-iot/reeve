using AwesomeAssertions;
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
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class NativeRegistrarOutcomeTests : IDisposable
{
    private const string Version = "2.0.0";
    private const string FixtureTypeId = "lazy-dependency";
    private const string FixtureDll = "PluginWithLazyDependency.dll";
    private const string ThrowingFixtureTypeId = "throwing-factory";
    private const string ThrowingFixtureDll = "PluginWithThrowingFactory.dll";
    private const string SchemaTypeId = "config-schema-fixture";
    private const string SchemaDll = "Reeve.Plugins.ConfigSchemaFixture.dll";
    private const string MatcherTypeId = "discovery-matcher-fixture";
    private const string MatcherDll = "PluginWithDiscoveryMatcher.dll";
    private const string PartialTypeId = "partial-type-load";
    private const string PartialDll = "PluginWithPartialTypeLoad.dll";
    private const string NoFactoryTypeId = "partial-type-load-no-factory";
    private const string NoFactoryDll = "PluginWithPartialTypeLoad.NoFactory.dll";

    private readonly List<string> _dirs = [];
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private readonly PluginRuntimeRecords _records;
    private FakeTargetableTypes _targetable = new();

    public NativeRegistrarOutcomeTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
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

    [Fact]
    public async Task A_factory_declaring_another_id_than_the_manifest_fails_at_the_version()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, "some-other-type");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("plugin_type_id_mismatch", Version) { RepeatsOnBoot = true });
        SingleOccurrence("some-other-type").Key.Version.Should().Be(Version);
    }

    [Fact]
    public async Task A_missing_entry_dll_fails_at_no_version()
    {
        var dir = NewDir();
        WriteManifest(dir, "missing-dll", "Absent.dll");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("entry_dll_missing", null));
        SingleOccurrence("missing-dll").Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task An_entry_dll_that_is_not_an_assembly_fails_at_the_version()
    {
        var dir = NewDir();
        WriteManifest(dir, "garbage", "Garbage.dll");
        File.WriteAllBytes(Path.Combine(dir, "Garbage.dll"), [1, 2, 3, 4, 5, 6, 7, 8]);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("not_a_managed_assembly", Version) { RepeatsOnBoot = true });
        SingleOccurrence("garbage").Key.Version.Should().Be(Version);
    }

    [Fact]
    public async Task An_entry_dll_the_host_cannot_read_fails_at_no_version()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        Assert.SkipWhen(Environment.UserName == "root", "root reads any file");
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        File.SetUnixFileMode(Path.Combine(dir, FixtureDll), UnixFileMode.None);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("not_a_managed_assembly", null));
        SingleOccurrence(FixtureTypeId).Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_factory_the_manifest_validator_rejects_fails_at_the_version_not_as_a_kind_change()
    {
        var dir = StageFixture("PluginWithInvalidManifest", "PluginWithInvalidManifest.dll", "invalid-manifest");
        _targetable = new FakeTargetableTypes("invalid-manifest");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        var failed = outcome.Result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Version.Should().Be(Version);
        failed.Reason.Should().StartWith("factory_rejected");
        failed.RepeatsOnBoot.Should().BeTrue();
    }

    [Fact]
    public async Task An_installed_manifest_that_requests_mqtt_outbound_registers()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId,
            """, "permissions": ["mqtt.outbound"], "hosts": ["broker.local"]""");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Ok(Version));
        _registry.Find(FixtureTypeId).Should().NotBeNull();
    }

    [Fact]
    public async Task A_factory_without_a_registration_fails_at_the_version_not_as_a_kind_change()
    {
        var dir = StageFixture("PluginForPreflight", "Reeve.Plugins.PreflightFixture.dll", "preflight-fixture-input");
        _targetable = new FakeTargetableTypes("preflight-fixture-input");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed(
            "factory_rejected: factories declared without a registration", Version) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task A_factory_that_throws_when_its_id_is_read_is_blamed_on_the_version_and_asks_for_a_restart()
    {
        var dir = StageFixture("PluginWithThrowingFactory", ThrowingFixtureDll, ThrowingFixtureTypeId);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("assembly_load_failed", Version) { RepeatsOnBoot = false });
        SingleOccurrence(ThrowingFixtureTypeId).Key.Version.Should().Be(Version);
    }

    [Fact]
    public async Task A_targetable_type_whose_artifact_exports_no_factory_is_a_kind_change_at_the_version()
    {
        var dir = StageFixture("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-now");
        _targetable = new FakeTargetableTypes("trigger-now");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
        SingleOccurrence("trigger-now").Key.Should().Be(new OccurrenceKey(
            "replica-a", SingleOccurrence("trigger-now").Key.Incarnation, new FaultSubject.Registration("trigger-now"), Version));
    }

    [Fact]
    public async Task The_rows_decide_a_kind_change_not_a_copy_read_earlier()
    {
        var dir = StageFixture("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-now");
        _records.ReplaceTargetable([]);
        _targetable = new FakeTargetableTypes("trigger-now");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task A_kind_change_whose_rows_cannot_be_read_is_a_fault_that_blames_no_version()
    {
        var dir = StageFixture("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-now");
        _targetable = FakeTargetableTypes.Unreadable();

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("could not read whether the type has instances", null));
        _records.Occurrences.ForType("trigger-now").Should().ContainSingle().Which.Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_type_without_instances_whose_artifact_exports_no_factory_is_not_applicable_and_records_nothing()
    {
        var dir = StageFixture("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-only");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.NotApplicable());
        _records.Occurrences.ForType("trigger-only").Should().BeEmpty();
        _registry.IsInstanceless("trigger-only", Version).Should().BeTrue(
            "the native registrar must publish the version-scoped kind used by config and options flow resolution");
    }

    [Fact]
    public async Task A_declined_native_registration_keeps_an_existing_instanceless_mark()
    {
        var dir = StageFixture("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-now");
        _targetable = new FakeTargetableTypes("trigger-now");
        _registry.MarkInstanceless("trigger-now", "1.0.0");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
        _registry.IsInstanceless("trigger-now", "1.0.0").Should().BeTrue();
        _registry.IsInstanceless("trigger-now", Version).Should().BeFalse();
    }

    [Fact]
    public async Task A_gate_decline_keeps_an_existing_instanceless_mark()
    {
        var dir = NewDir();
        WriteManifest(dir, "trigger-now", "Missing.dll");
        _registry.MarkInstanceless("trigger-now", "1.0.0");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().BeOfType<CallResult.Failed>();
        _registry.IsInstanceless("trigger-now", "1.0.0").Should().BeTrue();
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
        const string typeId = "trigger-only";
        var dir = StageFixture("PluginWithTrigger", "PluginWithTrigger.dll", typeId);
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
        WriteManifest(dir, "instances", "Reeve.Plugins.Dropped.dll");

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
            missing, Convert.ToBase64String(new byte[64]), null, Convert.ToBase64String(new byte[32]), null);

        result.Reason.Should().Be(PluginSignatureVerifier.ArtifactUnreadable);
    }

    [Fact]
    public async Task A_first_install_of_a_version_with_boot_only_parts_has_them_pending()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.BootOnlyPartsPending.Should().BeTrue();
    }

    [Fact]
    public async Task A_version_whose_boot_only_parts_booted_at_it_has_none_pending()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(FixtureTypeId, BootOnlyPartKinds.Registrations, Version);

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.BootOnlyPartsPending.Should().BeFalse();
    }

    [Fact]
    public async Task An_update_from_a_booted_version_with_boot_only_parts_has_them_pending()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(FixtureTypeId, BootOnlyPartKinds.Registrations, "1.0.0");

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.BootOnlyPartsPending.Should().BeTrue();
    }

    [Fact]
    public async Task An_update_that_drops_the_booted_boot_only_parts_has_them_pending()
    {
        var dir = StageFixture("PluginWithConfigSchema", SchemaDll, SchemaTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(SchemaTypeId, BootOnlyPartKinds.WorkflowBlocks, "1.0.0");

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.BootOnlyPartsPending.Should().BeTrue();
    }

    [Fact]
    public async Task A_version_without_boot_only_parts_over_nothing_booted_has_none_pending()
    {
        var dir = StageFixture("PluginWithConfigSchema", SchemaDll, SchemaTypeId);

        var outcome = await Registrar(new NativeBootLedger()).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.BootOnlyPartsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_first_install_with_discovery_matchers_puts_them_in_the_index_with_nothing_pending()
    {
        var dir = StageFixture("PluginWithDiscoveryMatcher", MatcherDll, MatcherTypeId);

        var outcome = await Registrar(new NativeBootLedger()).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.BootOnlyPartsPending.Should().BeFalse();
        outcome.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
        _registry.MatcherIndex.Match(FixtureCandidate()).Should().Be(MatcherTypeId);
    }

    [Fact]
    public async Task An_update_replaces_the_matchers_of_the_previous_version()
    {
        RegisterPreviousVersionWithMatcher(MatcherTypeId);
        var dir = StageFixture("PluginWithDiscoveryMatcher", MatcherDll, MatcherTypeId);

        var outcome = await Registrar(new NativeBootLedger()).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.BootOnlyPartsPending.Should().BeFalse();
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
        outcome.BootOnlyPartsPending.Should().BeFalse();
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

    [Fact]
    public async Task A_declined_registration_reports_no_boot_only_parts_pending()
    {
        var dir = NewDir();
        WriteManifest(dir, "instances", "Reeve.Plugins.Dropped.dll");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.BootOnlyPartsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_first_install_names_every_kind_its_version_declares()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.BootOnlyPartsPending.Should().BeTrue();
        outcome.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.Registrations);
    }

    [Fact]
    public async Task An_update_that_drops_the_booted_parts_names_no_kind()
    {
        var dir = StageFixture("PluginWithConfigSchema", SchemaDll, SchemaTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(SchemaTypeId, BootOnlyPartKinds.WorkflowBlocks, "1.0.0");

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.BootOnlyPartsPending.Should().BeTrue();
        outcome.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
    }

    [Fact]
    public async Task Parts_booted_at_the_version_are_not_named()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(FixtureTypeId, BootOnlyPartKinds.Registrations, Version);

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.BootOnlyPartsPending.Should().BeFalse();
        outcome.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
    }

    [Fact]
    public async Task A_kind_recorded_at_the_version_after_boot_drops_out_of_the_named_kinds()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(FixtureTypeId, BootOnlyPartKinds.Registrations, "1.0.0");
        ledger.RecordPartsLoaded(FixtureTypeId, BootOnlyPartKinds.WorkflowBlocks, Version);

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.BootOnlyPartsPending.Should().BeTrue();
        outcome.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.Registrations & ~BootOnlyPartKinds.WorkflowBlocks);
    }

    [Fact]
    public async Task Every_kind_recorded_at_the_version_after_boot_leaves_nothing_pending()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(FixtureTypeId, BootOnlyPartKinds.Registrations, "1.0.0");
        ledger.RecordPartsLoaded(FixtureTypeId, BootOnlyPartKinds.Triggers, Version);
        ledger.RecordPartsLoaded(FixtureTypeId, BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers, Version);

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.BootOnlyPartsPending.Should().BeFalse();
        outcome.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
    }

    [Fact]
    public async Task A_kind_unloaded_after_boot_that_the_version_no_longer_declares_leaves_nothing_pending()
    {
        var dir = StageFixture("PluginWithConfigSchema", SchemaDll, SchemaTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(SchemaTypeId, BootOnlyPartKinds.WorkflowBlocks, "1.0.0");

        ledger.RecordPartsUnloaded(SchemaTypeId, BootOnlyPartKinds.WorkflowBlocks);

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);
        outcome.BootOnlyPartsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_kind_unloaded_after_boot_that_the_version_declares_is_named()
    {
        var dir = StageFixture("PluginWithLazyDependency", FixtureDll, FixtureTypeId);
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts(FixtureTypeId, BootOnlyPartKinds.Registrations, Version);

        ledger.RecordPartsUnloaded(FixtureTypeId, BootOnlyPartKinds.WorkflowBlocks);

        var outcome = await Registrar(ledger).RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);
        outcome.BootOnlyPartsPending.Should().BeTrue();
        outcome.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.WorkflowBlocks);
    }

    [Fact]
    public async Task A_partial_type_load_registers_and_records_a_fault_at_its_version()
    {
        var dir = StagePartialTypeLoad();

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.Result.Should().Be(new CallResult.Ok(Version));
        var occurrence = SingleOccurrence(PartialTypeId);
        occurrence.Key.Version.Should().Be(Version);
        occurrence.Key.Subject.Should().Be(new FaultSubject.Registration(PartialTypeId));
    }

    [Fact]
    public async Task A_partial_type_load_is_a_fault_the_roll_halts_on_at_its_version()
    {
        var dir = StagePartialTypeLoad();
        await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        RollFaults.Unacknowledged(
                Version, [], _records.Read(PartialTypeId), "replica-a", Guid.NewGuid(), new Dictionary<string, long>())
            .Should().HaveCount(1);
        RollFaults.Unacknowledged(
                "1.0.0", [], _records.Read(PartialTypeId), "replica-a", Guid.NewGuid(), new Dictionary<string, long>())
            .Should().BeEmpty();
    }

    [Fact]
    public async Task A_partial_type_load_without_a_factory_records_a_fault_at_its_version()
    {
        var dir = StagePartialTypeLoad("PluginWithPartialTypeLoad.NoFactory", NoFactoryDll, NoFactoryTypeId);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.Result.Should().Be(new CallResult.NotApplicable());
        var occurrence = SingleOccurrence(NoFactoryTypeId);
        occurrence.Key.Version.Should().Be(Version);
        occurrence.Count.Should().Be(1);
        occurrence.LatestReason.Should().StartWith("partial type load");
        RollFaults.Unacknowledged(
                Version, [], _records.Read(NoFactoryTypeId), "replica-a", Guid.NewGuid(), new Dictionary<string, long>())
            .Should().HaveCount(1);
    }

    [Fact]
    public async Task A_partial_type_load_whose_registration_is_refused_records_a_fault_at_its_version()
    {
        var dir = StagePartialTypeLoad(pluginTypeId: "partial-mismatch");

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, CancellationToken.None);

        outcome.Result.Should().Be(new CallResult.Failed("plugin_type_id_mismatch", Version) { RepeatsOnBoot = true });
        var occurrence = SingleOccurrence("partial-mismatch");
        occurrence.Key.Version.Should().Be(Version);
        occurrence.Count.Should().Be(2);
    }

    private NativeRegistrar Registrar(NativeBootLedger? ledger = null) =>
        new(new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<IServiceScopeFactory>(),
                Options.Create(new PluginsOptions()),
                Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<IServiceScopeFactory>())),
            _registry,
            NullLogger<NativeRegistrar>.Instance,
            _targetable,
            _records,
            ledger ?? new NativeBootLedger(),
            new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []),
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

    private string StageFixture(string fixture, string entryDll, string pluginTypeId, string permissions = "")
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

        WriteManifest(dir, pluginTypeId, entryDll, permissions);
        return dir;
    }

    private string StagePartialTypeLoad(
        string fixture = "PluginWithPartialTypeLoad", string entryDll = PartialDll, string pluginTypeId = PartialTypeId)
    {
        var dir = StageFixture(fixture, entryDll, pluginTypeId);
        var missing = Path.Combine(dir, "PluginWithPartialTypeLoad.Missing.dll");
        if (File.Exists(missing))
            File.Delete(missing);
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
        _registry.TryRegister(previous, PluginFactoryOrigin.HotNativeInstall, "1.0.0",
            [new DiscoveryMatcher(pluginTypeId, "mdns", new Dictionary<string, string> { ["service"] = "_previous._tcp" }, null)])
            .Should().BeTrue();
    }

    private static void WriteManifest(string dir, string pluginTypeId, string entryDll, string permissions = "") =>
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{Version}}",
              "displayName": "{{pluginTypeId}}",
              "loader": "native",
              "dllAssetName": "{{entryDll}}"{{permissions}}
            }
            """);
}
