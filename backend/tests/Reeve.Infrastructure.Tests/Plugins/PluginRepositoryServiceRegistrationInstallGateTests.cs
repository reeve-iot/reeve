using System.Formats.Tar;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Reflection.Emit;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Hosts;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceRegistrationInstallGateTests : IDisposable
{
    private const string OciHost = "registry.example";
    private const string Version = "1.0.0";

    private readonly ReeveDbContext _db;
    private readonly IAuthorizationService _authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter _auditWriter = Substitute.For<IAuditWriter>();
    private readonly List<Reeve.Application.Auditing.AuditEntry> _audits = [];
    private readonly Reeve.Application.Repositories.IOciArtifactClient _oci =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly IWasmHotInstaller _wasmHotInstaller = Substitute.For<IWasmHotInstaller>();
    private readonly Guid _actorId = Guid.NewGuid();
    private readonly Guid _repoId = Guid.NewGuid();
    private readonly string _pluginsRoot =
        Path.Combine(Path.GetTempPath(), "reeve-reg-gate-" + Guid.NewGuid().ToString("N"));
    private string _entrySha256 = "";
    private Reeve.Application.Versioning.IHostRuntimeVersion _hostRuntime =
        Reeve.Application.Versioning.HostRuntimeVersion.Current;
    private byte[] _entryBytes = [];
    private bool _requireSignature;
    private bool _requireSignatureWasm;
    private string _buildDirectory = "";

    public PluginRepositoryServiceRegistrationInstallGateTests()
    {
        _db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        TestPoolRows.AddDefault(_db);

        _authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        _authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(
                new[] { PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove }));
        _auditWriter.WriteAsync(Arg.Do<Reeve.Application.Auditing.AuditEntry>(_audits.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { if (Directory.Exists(_pluginsRoot)) Directory.Delete(_pluginsRoot, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task An_artifact_without_a_declaration_is_refused_at_install()
    {
        StageLayer("PluginWithDuplicateId", "DuplicateId.dll");
        SeedRelease("duplicate-id", "DuplicateId.dll");

        var caught = await CatchInstallAsync();

        var refusal = caught.Should().BeOfType<PluginInstallFailedException>().Which;
        refusal.Reason.Should().Be("declaration_missing");
        refusal.Message.Should().Contain("Update it", "the operator is told to update the plugin");
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        await _oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.install.failed"
                && AuditMetadataReader.Reason(entry) == "declaration_missing"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pending_approval_on_a_release_without_a_declaration_is_refused_at_the_gate()
    {
        StageLayer("PluginWithDuplicateId", "DuplicateId.dll");
        SeedRelease("duplicate-id", "DuplicateId.dll");
        var subscription = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "duplicate-id", _repoId, "0.9.0", PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        subscription.SetPendingApproval(
            Version, Reeve.Infrastructure.Plugins.AutoUpdateHostGate.HoldAnomaliesJson(PluginAnomalyCodes.UnsignedInstall, upgradeHostCures: false), DateTimeOffset.UnixEpoch);
        _db.PluginAutoUpdateSubscriptions.Add(subscription);
        await _db.SaveChangesAsync();

        var caught = await CatchInstallAsync(Request() with { WorkloadConsentAcknowledged = true });

        caught.Should().BeOfType<PluginInstallFailedException>().Which.Reason.Should().Be("declaration_missing");
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        (await _db.PluginAutoUpdateSubscriptions.SingleAsync()).PendingApprovalVersion.Should().Be(Version,
            "the park stays until a release with a declaration replaces it");
    }

    [Fact]
    public async Task An_artifact_that_declares_nothing_is_refused()
    {
        StageLayer("PluginWithBareFactory", "BareFactory.dll");
        SeedRelease("bare-factory", "BareFactory.dll", declared: Declared("PluginWithBareFactory", null, "bare-factory"));

        var caught = await CatchInstallAsync();

        caught.Should().BeOfType<PluginInstallFailedException>().Which.Reason.Should().Be("nothing_declared");
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_artifact_with_a_block_the_host_refuses_is_refused()
    {
        StageLayer("PluginWithRefusedBlock", "RefusedBlock.dll");
        SeedRelease("refused-block", "RefusedBlock.dll", declared: Declared("PluginWithRefusedBlock", null, "refused-block"));

        var caught = await CatchInstallAsync();

        var refusal = caught.Should().BeOfType<PluginInstallFailedException>().Which;
        refusal.Reason.Should().Be(PluginRepositoryService.BlockDeclarationRefusedReason);
        refusal.Message.Should().Contain("refused.json-input", "the operator is told which block the host refuses");
        refusal.Message.Should().Contain("refuses its shape", "the operator is told the category of the refusal");
        refusal.Message.Should().NotContain("Exception", "the text of the block's own exception stays in the log");
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.install.failed"
                && AuditMetadataReader.Reason(entry) == PluginRepositoryService.BlockDeclarationRefusedReason),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_artifact_with_a_trigger_type_declared_twice_is_refused_naming_the_check()
    {
        var trigger = new Reeve.PluginPackaging.Declarations.TriggerTypeDescriptor("fixture.twice", "Twice", "Declared twice.", [], []);
        await AssertPartsRefusedAsync(
            descriptor => descriptor with { Parts = descriptor.Parts with { Triggers = [trigger, trigger] } },
            "trigger type", "twice");
    }

    [Fact]
    public async Task An_artifact_with_an_alert_subscriber_declared_twice_is_refused_naming_the_check()
    {
        var subscriber = new Reeve.PluginPackaging.Declarations.AlertSubscriberDescriptor("FixtureSubscriber");
        await AssertPartsRefusedAsync(
            descriptor => descriptor with { Parts = descriptor.Parts with { AlertSubscribers = [subscriber, subscriber] } },
            "alert subscriber", "twice");
    }

    private async Task AssertPartsRefusedAsync(
        Func<Reeve.PluginPackaging.Declarations.PluginTypeDescriptor, Reeve.PluginPackaging.Declarations.PluginTypeDescriptor> adjust,
        params string[] namedInTheProblem)
    {
        StageLayer("PluginWithDuplicateId", "DuplicateId.dll");
        SeedRelease(
            "duplicate-id", "DuplicateId.dll",
            declared: Reeve.Tests.Shared.DeclaredManifests.Section(FixtureDll("PluginWithDuplicateId", null), "duplicate-id", adjust));

        var caught = await CatchInstallAsync();

        var refusal = caught.Should().BeOfType<PluginInstallFailedException>().Which;
        refusal.Reason.Should().Be("invalid_declaration");
        refusal.Message.Should().ContainAll(namedInTheProblem);
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.install.failed"
                && AuditMetadataReader.Reason(entry) == "invalid_declaration"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_block_that_is_not_an_action_does_not_refuse_its_plugin_at_the_gate()
    {
        StageLayer("PluginWithControlFlowBlock", "ControlFlowBlock.dll");
        SeedRelease("control-flow-block", "ControlFlowBlock.dll", declared: Declared("PluginWithControlFlowBlock", null, "control-flow-block"));

        var caught = await CatchInstallAsync();

        caught.Should().BeNull("only the offending block is refused, when the registry reads it");
    }

    [Fact]
    public async Task Installing_an_artifact_that_declares_a_factory_passes_the_gate()
    {
        StageLayer("PluginWithDuplicateId", "DuplicateId.dll");
        SeedRelease("duplicate-id", "DuplicateId.dll", declared: Declared("PluginWithDuplicateId", null, "duplicate-id"));

        var caught = await CatchInstallAsync();

        caught.Should().BeNull();
        (await _db.PluginInstallations.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_signed_install_writes_its_audit_trail_after_the_download()
    {
        StageLayer("PluginWithDuplicateId", "DuplicateId.dll");
        SeedRelease("duplicate-id", "DuplicateId.dll", ReleaseSignature.Valid, declared: Declared("PluginWithDuplicateId", null, "duplicate-id"));

        var caught = await CatchInstallAsync();

        caught.Should().BeNull();
        var releaseId = (await _db.PluginRepositoryReleases.SingleAsync()).Id;
        var installedPath = Directory.GetFiles(_pluginsRoot, "DuplicateId.dll", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        var release = $"{{\"Slug\":\"{OciHost}/reeve-plugin-duplicate-id\",\"Version\":\"{Version}\"";
        _audits.Should().AllSatisfy(entry =>
        {
            entry.ActorUserId.Should().Be(_actorId);
            entry.EntityType.Should().Be("PluginRepositoryRelease");
            entry.EntityId.Should().Be(releaseId);
        });
        _audits.Select(entry => (entry.Action, System.Text.Json.JsonSerializer.Serialize(entry.Metadata))).Should().Equal(
            ("plugin.install.started", release + "}"),
            ("plugin.signature.verified", release + ",\"reason\":null}"),
            ("plugin.permissions.granted", release + ",\"PluginTypeId\":\"duplicate-id\",\"grantedCodes\":[],\"grantedDeviceTypes\":[],\"grantedHosts\":[]}"),
            ("plugin.install.succeeded", release + ",\"PluginTypeId\":\"duplicate-id\",\"assemblyPath\":" + System.Text.Json.JsonSerializer.Serialize(installedPath) + "}"));
    }

    [Fact]
    public async Task The_gate_loads_no_assembly()
    {
        StageLayer("PluginWithDuplicateId", "DuplicateId.dll");
        SeedRelease("duplicate-id", "DuplicateId.dll", declared: Declared("PluginWithDuplicateId", null, "duplicate-id"));
        var root = Path.GetFullPath(_pluginsRoot) + Path.DirectorySeparatorChar;
        var loaded = new System.Collections.Concurrent.ConcurrentBag<string>();
        void OnLoad(object? sender, AssemblyLoadEventArgs args)
        {
            if (!args.LoadedAssembly.IsDynamic && args.LoadedAssembly.Location.StartsWith(root, StringComparison.Ordinal))
            {
                loaded.Add(args.LoadedAssembly.Location);
            }
        }

        AppDomain.CurrentDomain.AssemblyLoad += OnLoad;
        Exception? caught;
        try
        {
            caught = await CatchInstallAsync();
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnLoad;
        }

        caught.Should().BeNull("the gate has to run to its end for the check below to mean anything");
        (await _db.PluginInstallations.CountAsync()).Should().Be(1);
        loaded.Should().BeEmpty();
    }

    [Fact]
    public async Task Installing_an_assembly_for_a_newer_runtime_is_refused_and_audited_before_recording()
    {
        var runtimeMajor = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;
        _hostRuntime = new Reeve.Application.Versioning.HostRuntimeVersion(runtimeMajor);
        var dllPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        try
        {
            var builder = new PersistedAssemblyBuilder(new AssemblyName("FuturePlugin"), typeof(object).Assembly);
            var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
            builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{runtimeMajor + 1}.0"]));
            builder.DefineDynamicModule("main");
            using (var stream = File.Create(dllPath)) builder.Save(stream);
            StageLayerFromFile(dllPath, "Future.dll");
            SeedRelease("future-runtime", "Future.dll", declared: Declared("PluginWithDuplicateId", null, "duplicate-id"));

            var act = () => CreateService().InstallAsync(_actorId, _repoId, Request(), cancellationToken: CancellationToken.None);

            var thrown = await act.Should().ThrowAsync<PluginInstallFailedException>();
            thrown.Which.Reason.Should().Be("target_framework_unsupported");
            (await _db.PluginInstallations.CountAsync()).Should().Be(0);
            await _auditWriter.Received(1).WriteAsync(
                Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.install.failed"),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            File.Delete(dllPath);
        }
    }

    [Theory]
    [InlineData("core:alerts")]
    [InlineData("..")]
    public async Task A_release_whose_type_id_claims_a_reserved_storage_namespace_is_refused_and_audited(string pluginTypeId)
    {
        StageLayer("PluginWithBareFactory", "BareFactory.dll");
        SeedRelease(pluginTypeId, "BareFactory.dll", declared: Declared("PluginWithDuplicateId", null, "duplicate-id"));

        var act = () => CreateService().InstallAsync(_actorId, _repoId, Request(), cancellationToken: CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PluginInstallFailedException>();
        thrown.Which.Reason.Should().Be("reserved_storage_namespace");
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.install.failed"
                && AuditMetadataReader.Reason(entry) == "reserved_storage_namespace"
                && AuditMetadataReader.Field(entry, "PluginTypeId") == pluginTypeId),
            Arg.Any<CancellationToken>());
    }

    public enum ReleaseSignature { None, Valid, Tampered }

    [Theory]
    [InlineData(true, ReleaseSignature.None, "signature_required")]
    [InlineData(true, ReleaseSignature.Tampered, "signature_required")]
    [InlineData(true, ReleaseSignature.Valid, "nothing_declared")]
    [InlineData(false, ReleaseSignature.None, "nothing_declared")]
    [InlineData(false, ReleaseSignature.Tampered, "nothing_declared")]
    public async Task RequireSignature_judges_an_oci_release_before_its_declaration_is_judged(
        bool requireSignature, ReleaseSignature signature, string expectedReason)
    {
        _requireSignature = requireSignature;
        StageLayer("PluginWithBareFactory", "BareFactory.dll", buildDirectory: TestBuildOutput.FixtureTargetFramework);
        SeedRelease("bare-factory", "BareFactory.dll", signature, declared: Declared("PluginWithBareFactory", null, "bare-factory"), buildsList: true);

        var act = () => CreateService().InstallAsync(_actorId, _repoId, Request(), cancellationToken: CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PluginInstallFailedException>();
        thrown.Which.Reason.Should().Be(expectedReason,
            "the declaration of this artifact names nothing, so any other reason means the gate never reached it");
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        (Directory.Exists(_pluginsRoot) ? Directory.GetFiles(_pluginsRoot, "BareFactory.dll", SearchOption.AllDirectories) : [])
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, ReleaseSignature.None, "plugin.signature.unsigned", true)]
    [InlineData(true, ReleaseSignature.Tampered, "plugin.signature.rejected", true)]
    [InlineData(true, ReleaseSignature.Valid, "plugin.signature.verified", false)]
    [InlineData(false, ReleaseSignature.None, "plugin.signature.unsigned", false)]
    [InlineData(false, ReleaseSignature.Tampered, "plugin.signature.rejected", false)]
    public async Task RequireSignatureWasm_judges_an_oci_wasm_release(
        bool requireSignatureWasm, ReleaseSignature signature, string auditAction, bool refused)
    {
        _requireSignatureWasm = requireSignatureWasm;
        StageLayerFromBytes([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00], "module.wasm");
        SeedRelease("wasm-module", "module.wasm", signature, loader: "wasm");

        Exception? caught = null;
        try
        {
            await CreateService().InstallAsync(_actorId, _repoId, Request(), cancellationToken: CancellationToken.None);
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == auditAction), Arg.Any<CancellationToken>());
        if (refused)
        {
            caught.Should().BeOfType<PluginInstallFailedException>().Which.Reason.Should().Be("signature_required");
            (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        }
        else
        {
            (caught as PluginInstallFailedException)?.Reason.Should().NotBe("signature_required");
        }
    }

    [Theory]
    [InlineData("config:host:host", false)]
    [InlineData("config:HOST:url", false)]
    [InlineData("config:Missing:host", true)]
    public async Task An_artifact_with_a_config_host_token_and_no_field_is_refused(
        string hostToken, bool refused)
    {
        StageLayer("PluginWithConfigSchema", "ConfigSchema.dll", "Reeve.Plugins.ConfigSchemaFixture");
        SeedRelease("config-schema-fixture", "ConfigSchema.dll", hostToken: hostToken, declared: Declared("PluginWithConfigSchema", "Reeve.Plugins.ConfigSchemaFixture", "config-schema-fixture"));

        var caught = await CatchInstallAsync();

        if (refused)
        {
            caught.Should().BeOfType<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_manifest");
            (await _db.PluginInstallations.CountAsync()).Should().Be(0);
            (await _db.PluginGrants.CountAsync()).Should().Be(0);
            (Directory.Exists(_pluginsRoot) ? Directory.GetFiles(_pluginsRoot, "ConfigSchema.dll", SearchOption.AllDirectories) : [])
                .Should().BeEmpty();
        }
        else
        {
            (caught as PluginInstallFailedException)?.Reason.Should().NotBe("invalid_manifest");
        }
    }

    [Theory]
    [InlineData("http://192.168.1.20", true)]
    [InlineData("192.168.1.20:8899", false)]
    public async Task An_update_that_carries_config_refuses_a_value_the_target_release_cannot_read_as_a_host(string value, bool refused)
    {
        StageLayer("PluginWithConfigSchema", "ConfigSchema.dll", "Reeve.Plugins.ConfigSchemaFixture");
        SeedRelease("config-schema-fixture", "ConfigSchema.dll", hostToken: "config:host:host", declared: Declared("PluginWithConfigSchema", "Reeve.Plugins.ConfigSchemaFixture", "config-schema-fixture"));
        var instance = new PluginInstance(Guid.NewGuid(), "config-schema-fixture", "Camera", false, DateTimeOffset.UnixEpoch);
        _db.PluginInstances.Add(instance);
        await _db.SaveChangesAsync();

        var caught = await CatchInstallAsync(Request() with
        {
            InstanceId = instance.Id,
            Config = new Dictionary<string, string> { ["host"] = value },
        });

        if (refused)
        {
            caught.Should().BeOfType<PluginConfigFieldInvalidException>().Which.InvalidFields.Should().Equal("host");
            (await _db.PluginInstallations.CountAsync()).Should().Be(0);
            (await _db.PluginGrants.CountAsync()).Should().Be(0);
        }
        else
        {
            caught.Should().NotBeOfType<PluginConfigFieldInvalidException>();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wasm_release_is_refused_before_anything_is_written_when_its_described_schema_lacks_the_host_field(bool faulted)
    {
        StageLayerFromBytes([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00], "module.wasm");
        SeedRelease("wasm-module", "module.wasm", loader: "wasm", hostToken: "config:Missing:host");
        _wasmHotInstaller.ConfigHostFaultsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<PluginConfigHostFault>>(
                faulted ? [PluginConfigHostFault.Of("config:Missing:host", PluginConfigHostTokenFault.UndeclaredField)] : []));

        var caught = await CatchInstallAsync();

        await _wasmHotInstaller.Received(1).ConfigHostFaultsAsync(
            Arg.Is<string>(path => path.EndsWith("module.wasm")),
            Arg.Is<IReadOnlyCollection<string>>(hosts => hosts.Contains("config:Missing:host")),
            Arg.Any<CancellationToken>());
        if (faulted)
        {
            caught.Should().BeOfType<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_manifest");
            (await _db.PluginInstallations.CountAsync()).Should().Be(0);
            (await _db.PluginGrants.CountAsync()).Should().Be(0);
        }
        else
        {
            (caught as PluginInstallFailedException)?.Reason.Should().NotBe("invalid_manifest");
        }
    }

    [Theory]
    [InlineData("PluginWithBareFactory", null, "bare-factory", null)]
    [InlineData("PluginWithRefusedBlock", null, "refused-block", null)]
    [InlineData("PluginWithConfigSchema", "Reeve.Plugins.ConfigSchemaFixture", "config-schema-fixture", "config:Missing:host")]
    public async Task An_update_awaiting_confirmation_is_stopped_before_its_staged_declaration_is_judged(
        string fixture, string? assemblyName, string pluginTypeId, string? hostToken)
    {
        StageLayer(fixture, "Staged.dll", assemblyName);
        SeedRelease(pluginTypeId, "Staged.dll", hostToken: hostToken, declared: Declared(fixture, assemblyName, pluginTypeId));

        var caught = await CatchInstallAsync(Request() with { AcknowledgedAnomalies = [] });

        caught.Should().BeOfType<PluginInstallRequiresConfirmationException>(
            "the gate refuses each of these artifacts once the update is confirmed, so it has not run yet");
        await _auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.install.failed"), Arg.Any<CancellationToken>());
    }

    private async Task<Exception?> CatchInstallAsync(Reeve.Contracts.InstallPluginFromRepositoryRequest? request = null)
    {
        try
        {
            await CreateService().InstallAsync(_actorId, _repoId, request ?? Request(), cancellationToken: CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static Reeve.Contracts.InstallPluginFromRepositoryRequest Request() =>
        new(Version, "Fixture Plugin", AcknowledgedAnomalies: [PluginAnomalyCodes.UnsignedInstall]);

    private void SeedRelease(
        string pluginTypeId, string assetName, ReleaseSignature signature = ReleaseSignature.None, string loader = "native",
        string? hostToken = null, System.Text.Json.Nodes.JsonNode? declared = null, bool buildsList = false)
    {
        using var key = new MlDsaTestKey();
        var assetField = loader == "wasm"
            ? $"\"moduleAssetName\": \"{assetName}\",\n  \"abiVersion\": \"{Reeve.PluginPackaging.PluginWasmAbi.CurrentAbiVersion}\""
            : $"\"dllAssetName\": \"{assetName}\"";
        var hostsField = hostToken is null ? "" : $",\n  \"permissions\": [\"http.outbound\"],\n  \"hosts\": [\"{hostToken}\"]";
        var declaredField = declared is null ? "" : $",\n  \"declared\": {declared.ToJsonString()}";
        var shaField = buildsList
            ? $"\"builds\": [{{ \"targetFramework\": \"{_buildDirectory}\", \"sha256\": \"{_entrySha256}\", \"minSdkVersion\": \"1.0.0\" }}]"
            : $"\"minSdkVersion\": \"1.0.0\",\n  \"sha256\": \"{_entrySha256}\"";
        var unsignedJson = $$"""
        {
          "pluginTypeId": "{{pluginTypeId}}",
          "version": "{{Version}}",
          "displayName": "{{pluginTypeId}}",
          "loader": "{{loader}}",
          {{assetField}},
          {{shaField}}{{hostsField}}{{declaredField}}
        }
        """;
        var manifestJson = signature == ReleaseSignature.None ? unsignedJson : WithSignature(key, unsignedJson, assetName, signature, buildsList);

        var repository = new PluginRepository(
            _repoId, $"{OciHost}/reeve-plugin-{pluginTypeId}", pluginTypeId, null, true,
            PluginRepositoryProvider.Oci, _actorId, DateTimeOffset.UnixEpoch);
        repository.SetSigningKey(key.PublicKeyBase64, null);
        _db.PluginRepositories.Add(repository);
        _db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), _repoId, Version, DateTimeOffset.UnixEpoch, manifestJson,
            $"{OciHost}/reeve-plugin-{pluginTypeId}:{Version}",
            "0000000000000000000000000000000000000000000000000000000000000000",
            isYanked: false, DateTimeOffset.UnixEpoch));
        _db.SaveChanges();
    }

    private string WithSignature(MlDsaTestKey key, string unsignedJson, string assetName, ReleaseSignature signature, bool buildsList)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(unsignedJson)!.AsObject();
        string value;
        if (signature == ReleaseSignature.Tampered)
        {
            value = key.SignPayload(Encoding.UTF8.GetBytes("other bytes"));
        }
        else
        {
            var scratch = Directory.CreateTempSubdirectory("reeve-gate-sign").FullName;
            try
            {
                var directory = buildsList ? Path.Combine(scratch, _buildDirectory) : scratch;
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, assetName);
                File.WriteAllBytes(path, _entryBytes);
                value = buildsList
                    ? key.SignBuild(unsignedJson, _buildDirectory, directory, assetName)
                    : key.SignSingleFile(unsignedJson, path);
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }

        if (buildsList)
            root["builds"]![0]!["signature"] = value;
        else
            root["signature"] = value;
        return root.ToJsonString();
    }

    private static System.Text.Json.Nodes.JsonNode Declared(string fixtureProject, string? assemblyName, string exportedTypeId) =>
        Reeve.Tests.Shared.DeclaredManifests.Section(FixtureDll(fixtureProject, assemblyName), exportedTypeId);

    private void StageLayer(string fixtureProject, string dllAssetName, string? assemblyName = null, string? buildDirectory = null) =>
        StageLayerFromFile(FixtureDll(fixtureProject, assemblyName), dllAssetName, buildDirectory);

    private static string FixtureDll(string fixtureProject, string? assemblyName)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixtureDll = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixtureProject,
            "bin", config, TestBuildOutput.FixtureTargetFramework, (assemblyName ?? fixtureProject) + ".dll"));
        File.Exists(fixtureDll).Should().BeTrue($"fixture '{fixtureProject}' must be built");
        return fixtureDll;
    }

    private void StageLayerFromFile(string sourceDll, string dllAssetName, string? buildDirectory = null) =>
        StageLayerFromBytes(File.ReadAllBytes(sourceDll), dllAssetName, buildDirectory);

    private void StageLayerFromBytes(byte[] dllBytes, string dllAssetName, string? buildDirectory = null)
    {
        _buildDirectory = buildDirectory ?? "";
        _entryBytes = dllBytes;
        _entrySha256 = PluginFixtureEntry.Sha256Of(dllBytes);
        using var ms = new MemoryStream();
        using (var writer = new TarWriter(ms, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, buildDirectory is null ? dllAssetName : $"{buildDirectory}/{dllAssetName}")
            {
                DataStream = new MemoryStream(dllBytes),
            });
        }
        var tar = ms.ToArray();

        _oci.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(tar));
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions
        {
            PluginsDirectory = _pluginsRoot,
            RequireSignature = _requireSignature,
            RequireSignatureWasm = _requireSignatureWasm,
        });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            _db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            _db, new DbTrustedKeysSource(_db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(_db),
            _authz,
            _auditWriter,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            _oci,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            _wasmHotInstaller,
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: _hostRuntime,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
