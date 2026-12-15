using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class WasmRegistrarOutcomeTests : IDisposable
{
    private const string Version = "3.1.0";
    private const string TypeId = "wasm-outcome";

    private readonly List<string> _dirs = [];
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
    private readonly IWasmRuntime _runtime = Substitute.For<IWasmRuntime>();
    private readonly IWasmModule _module = Substitute.For<IWasmModule>();
    private readonly PluginRuntimeRecords _records;
    private FakeTargetableTypes _targetable = new();
    private readonly TriggerPluginRegistry _triggerRegistry = new([], []);
    private readonly WorkflowBlockRegistry _blockRegistry = new([], [], true);

    public WasmRegistrarOutcomeTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        _records = new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(false, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
        _runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(_module);
    }

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_factory_kind_registers_ok_at_the_version_and_records_nothing()
    {
        Describes(WasmPluginKind.HttpEndpoint);

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Ok(Version));
        outcome.Call.Subject.Should().Be(new FaultSubject.Registration(TypeId));
        _records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Theory]
    [InlineData(WasmPluginKind.Trigger)]
    [InlineData(WasmPluginKind.Block)]
    public async Task A_targetable_type_registered_as_a_trigger_kind_is_a_failed_registration_at_that_version(
        WasmPluginKind kind)
    {
        Describes(WasmPluginKind.HttpEndpoint);
        (await Register()).Result.Should().Be(new CallResult.Ok(Version));
        _targetable = new FakeTargetableTypes(TypeId);
        Describes(kind);

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
        SingleOccurrence().Key.Version.Should().Be(Version);
        _registry.Find(TypeId).Should().BeNull("the registrar's sweep left no factory, and the registry stays as it left it");
    }

    [Fact]
    public async Task The_rows_decide_a_kind_change_not_a_copy_read_earlier()
    {
        _records.ReplaceTargetable([]);
        Describes(WasmPluginKind.Trigger);
        _targetable.Add(TypeId);

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
        SingleOccurrence().Key.Version.Should().Be(Version);
    }

    [Fact]
    public async Task A_kind_change_whose_rows_cannot_be_read_is_a_fault_that_blames_no_version()
    {
        _targetable = FakeTargetableTypes.Unreadable();
        Describes(WasmPluginKind.Block);

        (await Register()).Result.Should().Be(new CallResult.Failed("could not read whether the type has instances", null));
        SingleOccurrence().Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_registration_cancelled_while_it_reads_the_rows_changes_nothing()
    {
        Describes(WasmPluginKind.HttpEndpoint);
        (await Register()).Result.Should().Be(new CallResult.Ok(Version));
        var factory = _registry.Find(TypeId);
        using var caller = new CancellationTokenSource();
        _targetable = FakeTargetableTypes.Cancelling(caller);
        Describes(WasmPluginKind.Trigger);

        var act = () => Register(ct: caller.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _registry.Find(TypeId).Should().BeSameAs(factory, "the rows are read before the registry changes");
        _records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_kind_change_the_host_refuses_changes_nothing_and_blames_the_version()
    {
        Describes(WasmPluginKind.HttpEndpoint);
        (await Register()).Result.Should().Be(new CallResult.Ok(Version));
        var factory = _registry.Find(TypeId);
        var native = Substitute.For<ITriggerPluginFactory>();
        native.TriggerTypeId.Returns(TypeId);
        _triggerRegistry.Register(native);
        _targetable = new FakeTargetableTypes(TypeId);
        Describes(WasmPluginKind.Trigger);

        var outcome = await Register();

        outcome.Registered.Should().BeFalse();
        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
        _registry.Find(TypeId).Should().BeSameAs(factory, "the refusal is decided before anything is swept");
    }

    [Fact]
    public async Task A_block_kind_change_the_host_refuses_changes_nothing_and_blames_the_version()
    {
        Describes(WasmPluginKind.HttpEndpoint);
        (await Register()).Result.Should().Be(new CallResult.Ok(Version));
        var factory = _registry.Find(TypeId);
        var native = Substitute.For<IWorkflowBlockFactory>();
        native.BlockTypeId.Returns("hello");
        native.DisplayName.Returns("Hello");
        native.Description.Returns("A native block");
        native.Category.Returns("Utility");
        native.Inputs.Returns([]);
        native.Outputs.Returns([]);
        _blockRegistry.ReplaceOwnedBlocks("acme.native-plugin", [native]);
        _targetable = new FakeTargetableTypes(TypeId);
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new WasmPluginDescriptor(
            "0.6.0",
            [new WasmBlockDescriptor("hello", "Hello", "A WASM block", "Utility", [], [], IsIdempotent: true)],
            WasmPluginKind.Block,
            RequestedPermissions: [])));

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("kind changed", Version) { RepeatsOnBoot = true });
        _registry.Find(TypeId).Should().BeSameAs(factory, "the refusal is decided before anything is swept");
    }

    [Fact]
    public async Task A_factory_kind_the_host_refuses_leaves_the_prior_kind_registered()
    {
        Describes(WasmPluginKind.Trigger);
        (await Register()).Registered.Should().BeTrue();
        _registry.TryRegister(new NativeStub(TypeId), PluginFactoryOrigin.HotNativeInstall, "9.9.9").Should().BeTrue();
        Describes(WasmPluginKind.HttpEndpoint);

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("id_held_by_non_wasm_factory", null));
        _triggerRegistry.Find(TypeId).Should().BeOfType<WasmTriggerPluginFactory>("the refusal is decided before anything is swept");
    }

    [Fact]
    public async Task A_trigger_updated_to_a_factory_leaves_nothing_in_the_trigger_lane()
    {
        Describes(WasmPluginKind.Trigger);
        (await Register()).Registered.Should().BeTrue();
        _triggerRegistry.Find(TypeId).Should().BeOfType<WasmTriggerPluginFactory>();
        Describes(WasmPluginKind.HttpEndpoint);

        (await Register()).Result.Should().Be(new CallResult.Ok(Version));

        _registry.Find(TypeId).Should().BeOfType<WasmPluginFactoryProxy>();
        _triggerRegistry.Find(TypeId).Should().BeNull();
    }

    [Fact]
    public async Task A_block_plugin_updated_to_a_factory_leaves_none_of_its_blocks()
    {
        var registrar = NewRegistrar();
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new WasmPluginDescriptor(
            "0.6.0",
            [
                new WasmBlockDescriptor(TypeId, "Main", "A WASM block", "Utility", [], [], IsIdempotent: true),
                new WasmBlockDescriptor("second-block", "Second", "A WASM block", "Utility", [], [], IsIdempotent: true),
            ],
            WasmPluginKind.Block,
            RequestedPermissions: [])));
        (await Register(registrar: registrar)).Registered.Should().BeTrue();
        _blockRegistry.Find("second-block").Should().NotBeNull();
        Describes(WasmPluginKind.HttpEndpoint);

        (await Register(registrar: registrar)).Result.Should().Be(new CallResult.Ok(Version));

        _registry.Find(TypeId).Should().BeOfType<WasmPluginFactoryProxy>();
        _blockRegistry.Find(TypeId).Should().BeNull();
        _blockRegistry.Find("second-block").Should().BeNull();
    }

    [Fact]
    public async Task A_factory_updated_to_a_factory_is_never_missing_from_the_registry()
    {
        Describes(WasmPluginKind.HttpEndpoint);
        (await Register()).Registered.Should().BeTrue();
        var seen = new List<IPluginFactory?>();
        _registry.Changed += id => seen.Add(_registry.Find(id));
        Describes(WasmPluginKind.NotificationSink);

        (await Register()).Registered.Should().BeTrue();

        seen.Should().NotBeEmpty().And.NotContainNulls("a factory update replaces the entry in one step");
    }

    [Fact]
    public async Task An_unrecognized_kind_declines_and_leaves_the_running_factory_registered()
    {
        Describes(WasmPluginKind.HttpEndpoint);
        (await Register()).Result.Should().Be(new CallResult.Ok(Version));
        var factory = _registry.Find(TypeId);
        Describes(WasmPluginKind.Unknown);

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("unrecognized_kind", Version) { RepeatsOnBoot = true });
        _registry.Find(TypeId).Should().BeSameAs(factory, "nothing is swept before a registration succeeds");
    }

    [Fact]
    public async Task A_refused_id_whose_rows_cannot_be_read_keeps_the_host_s_refusal()
    {
        var native = Substitute.For<ITriggerPluginFactory>();
        native.TriggerTypeId.Returns(TypeId);
        _triggerRegistry.Register(native);
        _targetable = FakeTargetableTypes.Unreadable();
        Describes(WasmPluginKind.Trigger);

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("id_held_by_non_wasm_factory", null));
    }

    [Fact]
    public async Task A_declined_trigger_kind_keeps_its_decline()
    {
        var native = Substitute.For<ITriggerPluginFactory>();
        native.TriggerTypeId.Returns(TypeId);
        _triggerRegistry.Register(native);
        Describes(WasmPluginKind.Trigger);

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("id_held_by_non_wasm_factory", null));
    }

    [Fact]
    public async Task A_declined_block_kind_keeps_its_decline()
    {
        var native = Substitute.For<IWorkflowBlockFactory>();
        native.BlockTypeId.Returns(TypeId);
        native.DisplayName.Returns("Native");
        native.Description.Returns("A native block");
        native.Category.Returns("Utility");
        native.Inputs.Returns([]);
        native.Outputs.Returns([]);
        _blockRegistry.ReplaceOwnedBlocks("acme.native-plugin", [native]);
        DescribesBlock();

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("id_held_by_non_wasm_factory", null));
    }

    [Fact]
    public async Task A_trigger_kind_without_instances_registers_ok_at_the_version_and_records_nothing()
    {
        Describes(WasmPluginKind.Trigger);

        var outcome = await Register();

        outcome.Registered.Should().BeTrue();
        outcome.Result.Should().Be(new CallResult.Ok(Version));
        _records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_block_kind_without_instances_registers_ok_at_the_version_and_records_nothing()
    {
        DescribesBlock();

        var outcome = await Register();

        outcome.Registered.Should().BeTrue();
        outcome.Result.Should().Be(new CallResult.Ok(Version));
        _records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_reserved_type_id_is_refused_and_repeats_on_boot()
    {
        var manifest = new InstalledPluginManifest(
            "types", DllAssetName: null, DirectoryPath: NewDirectory(),
            LoaderKind: PluginLoaderKind.Wasm, ModuleAssetName: "plugin.wasm", AbiVersion: "1.0.0",
            RawManifestJson: """{"loader":"wasm","minSdkVersion":"1.0.0"}""");

        var outcome = await RegisterManifest(manifest);

        outcome.Result.Should().Be(new CallResult.Failed("reserved_plugin_type_id", null) { RepeatsOnBoot = true });
    }

    [Theory]
    [InlineData("core:widgets")]
    [InlineData("core:plugin-artifacts")]
    [InlineData("acme:storage")]
    [InlineData("..")]
    [InlineData(".")]
    public async Task A_type_id_that_would_claim_another_storage_namespace_is_refused_and_repeats_on_boot(string typeId)
    {
        var manifest = new InstalledPluginManifest(
            typeId, DllAssetName: null, DirectoryPath: NewDirectory(),
            LoaderKind: PluginLoaderKind.Wasm, ModuleAssetName: "plugin.wasm", AbiVersion: "1.0.0",
            RawManifestJson: """{"loader":"wasm","minSdkVersion":"1.0.0"}""");

        var outcome = await RegisterManifest(manifest);

        outcome.Result.Should().Be(new CallResult.Failed("reserved_storage_namespace", null) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task A_manifest_without_a_module_name_is_refused_and_repeats_on_boot()
    {
        var manifest = new InstalledPluginManifest(
            TypeId, DllAssetName: null, DirectoryPath: NewDirectory(),
            LoaderKind: PluginLoaderKind.Wasm, ModuleAssetName: null, AbiVersion: "1.0.0",
            RawManifestJson: """{"loader":"wasm","minSdkVersion":"1.0.0"}""");

        var outcome = await RegisterManifest(manifest);

        outcome.Result.Should().Be(new CallResult.Failed("missing_module_asset_name", null) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task A_module_path_outside_the_install_directory_is_refused_and_repeats_on_boot()
    {
        var manifest = new InstalledPluginManifest(
            TypeId, DllAssetName: null, DirectoryPath: NewDirectory(),
            LoaderKind: PluginLoaderKind.Wasm, ModuleAssetName: "../escape.wasm", AbiVersion: "1.0.0",
            RawManifestJson: """{"loader":"wasm","minSdkVersion":"1.0.0"}""");

        var outcome = await RegisterManifest(manifest);

        outcome.Result.Should().Be(new CallResult.Failed("module_path_escapes_install_dir", null) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task A_manifest_of_another_loader_is_refused_at_the_version_and_repeats_on_boot()
    {
        var manifest = new InstalledPluginManifest(
            TypeId, DllAssetName: "plugin.dll", DirectoryPath: NewDirectory(),
            LoaderKind: PluginLoaderKind.Native, ModuleAssetName: null, AbiVersion: null);

        var outcome = await RegisterManifest(manifest);

        outcome.Result.Should().Be(new CallResult.Failed("not_a_wasm_manifest", Version) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task An_unsigned_module_is_refused_and_repeats_on_boot_when_signatures_are_required()
    {
        var dir = NewDirectory();
        File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        var manifest = new InstalledPluginManifest(
            TypeId, DllAssetName: null, DirectoryPath: dir,
            LoaderKind: PluginLoaderKind.Wasm, ModuleAssetName: "plugin.wasm", AbiVersion: "1.0.0",
            RawManifestJson: """{"loader":"wasm","minSdkVersion":"1.0.0"}""");

        var outcome = await RegisterManifest(manifest, requireSignature: true);

        var failed = outcome.Result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().StartWith("signature_");
        failed.RepeatsOnBoot.Should().BeTrue();
    }

    [Theory]
    [InlineData("artifact_unreadable", false)]
    [InlineData("key_not_configured", true)]
    [InlineData("signature_invalid", true)]
    public void A_signature_refusal_repeats_on_boot_unless_the_module_could_not_be_read(
        string verifierReason, bool repeatsOnBoot)
    {
        WasmManifestGate.SignatureDeclineRepeatsOnBoot(verifierReason).Should().Be(repeatsOnBoot);
    }

    [Theory]
    [InlineData("guest trap", true)]
    [InlineData("disposed runtime", false)]
    [InlineData("unasked cancellation", false)]
    public void A_describe_fault_is_the_module_s_only_when_the_process_is_not_at_fault(
        string fault, bool repeatsOnBoot)
    {
        Exception exception = fault switch
        {
            "guest trap" => new InvalidOperationException("trap"),
            "disposed runtime" => new ObjectDisposedException("runtime"),
            _ => new OperationCanceledException("guest timeout"),
        };

        WasmManifestGate.DescribeFailureRepeatsOnBoot(exception).Should().Be(repeatsOnBoot);
    }

    [Fact]
    public async Task A_guest_trap_in_describe_fails_at_the_version()
    {
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("trap"));

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("describe_failed", Version) { RepeatsOnBoot = true });
        SingleOccurrence().Key.Version.Should().Be(Version);
    }

    [Fact]
    public async Task A_module_the_host_cannot_read_fails_at_no_version()
    {
        _runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Throws(new IOException("disk"));

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("module_unreadable", null));
        SingleOccurrence().Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_describe_the_caller_cancels_throws_and_records_nothing()
    {
        using var cts = new CancellationTokenSource();
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            cts.Cancel();
            return Task.FromException<WasmPluginDescriptor>(new OperationCanceledException(cts.Token));
        });

        var act = () => Register(ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancellation_inside_describe_that_the_caller_did_not_ask_for_is_not_the_module_s_alone()
    {
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException("guest timeout"));

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("describe_failed", Version));
    }

    [Fact]
    public async Task A_runtime_disposed_inside_describe_fails_at_the_version_but_does_not_repeat()
    {
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>())
            .ThrowsAsync(new ObjectDisposedException("runtime"));

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("describe_failed", Version));
    }

    [Fact]
    public async Task An_unsupported_abi_fails_at_the_version()
    {
        var outcome = await Register(abiVersion: "99.0.0");

        outcome.Result.Should().Be(new CallResult.Failed("unsupported_abi_version", Version) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task A_missing_module_file_fails_at_no_version()
    {
        var outcome = await Register(writeModule: false);

        outcome.Result.Should().Be(new CallResult.Failed("module_file_missing", null));
        SingleOccurrence().Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task An_echo_mismatch_fails_at_the_version()
    {
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.HttpEndpoint, RequestedPermissions: ["http.outbound"])));

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("echo_mismatch", Version) { RepeatsOnBoot = true });
    }

    [Fact]
    public async Task An_id_held_by_a_native_factory_fails_at_no_version()
    {
        _registry.TryRegister(new NativeStub(TypeId), PluginFactoryOrigin.HotNativeInstall, "9.9.9").Should().BeTrue();
        Describes(WasmPluginKind.HttpEndpoint);

        var outcome = await Register();

        outcome.Result.Should().Be(new CallResult.Failed("id_held_by_non_wasm_factory", null));
        SingleOccurrence().Key.Version.Should().BeNull();
    }

    private void Describes(WasmPluginKind kind) =>
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], kind, RequestedPermissions: [])));

    private void DescribesBlock() =>
        _runtime.DescribeAsync(_module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor(
                "0.6.0",
                [new WasmBlockDescriptor(TypeId, "Main", "A WASM block", "Utility", [], [], IsIdempotent: true)],
                WasmPluginKind.Block,
                RequestedPermissions: [])));

    private async Task<WasmRegisterOutcome> RegisterManifest(
        InstalledPluginManifest manifest, bool requireSignature = false) =>
        await NewRegistrar(requireSignature).RegisterOrReplaceAsync(manifest, Version, default);

    private string NewDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wasm-registrar-outcome-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private async Task<WasmRegisterOutcome> Register(
        string abiVersion = "1.0.0", bool writeModule = true, WasmRegistrar? registrar = null, CancellationToken ct = default)
    {
        var dir = NewDirectory();
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{TypeId}}",
              "version": "{{Version}}",
              "displayName": "Wasm",
              "loader": "wasm",
              "minSdkVersion": "1.0.0",
              "moduleAssetName": "plugin.wasm",
              "abiVersion": "{{abiVersion}}",
              "permissions": [],
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        if (writeModule)
        {
            File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        }

        return await (registrar ?? NewRegistrar()).RegisterOrReplaceAsync(InstalledPluginManifest.TryRead(dir)!, Version, ct);
    }

    private WasmRegistrar NewRegistrar(bool requireSignature = false) =>
        new(
            _runtime,
            _registry,
            _blockRegistry,
            _triggerRegistry,
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Options.Create(new PluginsOptions { RequireSignatureWasm = requireSignature }),
            NullLogger<WasmRegistrar>.Instance,
            _targetable,
            TestTypeRegistry.Create(), _records, Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private FaultOccurrences SingleOccurrence() =>
        _records.Occurrences.ForType(TypeId).Should().ContainSingle().Subject;

    private sealed class NativeStub(string id) : IPluginFactory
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
