using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Secrets;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Testing;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManagementServiceSecretParameterPolicyTests
{
    internal const string TypeId = "external-plugin";
    private static readonly string ManifestJson = """
        {"schemaVersion":1,"workloads":[{"id":"adapter","displayName":"Adapter","image":{"ref":"registry.example.com/adapter","digest":"sha256:0000000000000000000000000000000000000000000000000000000000000000"},"kind":"service","parameters":[{"name":"API_KEY","type":"password","required":false}],"health":{"mode":"container"},"extensions":{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}}]}
        """;

    [Fact]
    public async Task Create_uses_the_installed_manifest_and_refuses_a_typed_workload_password()
    {
        await using var db = CreateDb();
        var (service, source, _) = CreateService(db);
        var act = () => service.CreateInstanceAsync(Guid.NewGuid(), Request("typed-secret"), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*workload password parameters*");
        await source.Received(1).GetForGroupAsync(TypeId, Arg.Any<CancellationToken>());
        (await db.PluginInstances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Create_accepts_a_workload_password_reference_from_the_installed_manifest()
    {
        await using var db = CreateDb();
        var (service, _, _) = CreateService(db);

        var response = await service.CreateInstanceAsync(Guid.NewGuid(), Request("ref:home-vault:app/adapter#API_KEY"), CancellationToken.None);

        response.Id.Should().NotBeEmpty();
        (await db.PluginInstances.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Create_without_deployment_parameters_succeeds_when_the_manifest_is_unavailable()
    {
        await using var db = CreateDb();
        var (service, source, _) = CreateService(db);
        source.GetForGroupAsync(TypeId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<WorkloadDeploymentContext?>(new InvalidOperationException("manifest unavailable")));

        var request = Request("unused") with { DeploymentParameters = null };
        var response = await service.CreateInstanceAsync(Guid.NewGuid(), request, CancellationToken.None);

        response.Id.Should().NotBeEmpty();
        (await db.PluginInstances.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Create_with_deployment_parameters_reports_unavailable_manifest_as_a_server_fault()
    {
        await using var db = CreateDb();
        var (service, source, _) = CreateService(db);
        source.GetForGroupAsync(TypeId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<WorkloadDeploymentContext?>(new InvalidOperationException("manifest unavailable")));

        var act = () => service.CreateInstanceAsync(Guid.NewGuid(), Request("ref:home-vault:app/adapter#API_KEY"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The workload deployment candidate is unavailable; parameter writes are refused.");
        (await db.PluginInstances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Create_of_an_instance_of_a_plugin_with_workloads_is_refused_while_a_provider_switch_is_pending()
    {
        await using var db = CreateDb();
        var gate = Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>();
        gate.EnsureNoneAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new Reeve.Application.Workloads.WorkloadProviderSwitchPendingException(
            new Reeve.Application.Workloads.WorkloadProviderSwitchPending("kubernetes", "docker", null, null, null))));
        var (service, _, _) = CreateService(db, switchGate: gate);

        var act = () => service.CreateInstanceAsync(Guid.NewGuid(), Request("ref:home-vault:app/adapter#API_KEY"), CancellationToken.None);

        await act.Should().ThrowAsync<Reeve.Application.Workloads.WorkloadProviderSwitchPendingException>();
        (await db.PluginInstances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Create_of_an_instance_of_a_plugin_without_workloads_is_not_held_by_a_pending_provider_switch()
    {
        await using var db = CreateDb();
        var gate = Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>();
        gate.EnsureNoneAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new Reeve.Application.Workloads.WorkloadProviderSwitchPendingException(
            new Reeve.Application.Workloads.WorkloadProviderSwitchPending("kubernetes", "docker", null, null, null))));
        var (service, source, _) = CreateService(db, switchGate: gate);
        source.GetForGroupAsync(TypeId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<WorkloadDeploymentContext?>(null));

        var response = await service.CreateInstanceAsync(Guid.NewGuid(), Request("unused") with { DeploymentParameters = null }, CancellationToken.None);

        response.Id.Should().NotBeEmpty();
        await gate.DidNotReceiveWithAnyArgs().EnsureNoneAsync(default);
    }

    [Fact]
    public async Task Options_style_update_can_resubmit_an_existing_typed_secret()
    {
        await using var db = CreateDb();
        var schema = new[] { new PluginConfigField("apiKey", "API key", PluginConfigFieldType.Password, false, true, null, null) };
        var (service, _, _) = CreateService(db, schema);
        var values = new Dictionary<string, string> { ["apiKey"] = "existing-typed-secret", ["host"] = "new" };

        await service.ValidateSecretBindingsAsync(Guid.NewGuid(), values, new Dictionary<string, string>
            { ["apiKey"] = "enc:protected-value", ["host"] = "old" }, schema, null, values,
            CancellationToken.None, new Dictionary<string, string> { ["apiKey"] = "existing-typed-secret", ["host"] = "old" });

        values["apiKey"].Should().Be("existing-typed-secret");
    }

    [Fact]
    public async Task Create_binding_two_secret_references_writes_every_bind_audit_row_one_at_a_time()
    {
        await using var db = CreateDb();
        var schema = new[]
        {
            new PluginConfigField("apiKey", "API key", PluginConfigFieldType.Password, false, true, null, null),
            new PluginConfigField("token", "Token", PluginConfigFieldType.Password, false, true, null, null),
        };
        var audit = new OneAtATimeAuditWriter();
        var (service, _, _) = CreateService(db, schema, audit);
        var config = new Dictionary<string, string>
        {
            ["apiKey"] = "ref:home-vault:app/adapter#API_KEY",
            ["token"] = "ref:home-vault:app/adapter#TOKEN",
        };

        var creating = service.CreateInstanceAsync(Guid.NewGuid(),
            new CreatePluginInstanceRequest(TypeId, "Adapter", false, config), CancellationToken.None);
        audit.CallerReturned();
        await creating.WaitAsync(TimeSpan.FromSeconds(30));

        audit.Written.Where(entry => entry.Action == "secrets.bind").Should().HaveCount(2);
        audit.FirstWriteHeld.Should().BeTrue("write 1 must still be open when the issuing call returns, or the overlap window is empty");
        audit.OverlapObserved.Should().BeFalse("the audit writer shares one scoped DbContext, which allows one operation at a time");
    }

    [Fact]
    public async Task Disabling_holds_the_workloads_before_the_plugin_stops()
    {
        await using var db = CreateDb();
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        var instances = Substitute.For<IPluginInstanceManager>();
        var (service, _, _) = CreateService(db, enforcer: enforcer, instances: instances);
        var id = await SeedInstanceAsync(db, enabled: true);

        await service.SetEnabledAsync(Guid.NewGuid(), id, false, CancellationToken.None);

        Received.InOrder(() =>
        {
            enforcer.EnforceInstanceAsync(id, Arg.Any<CancellationToken>());
            instances.StopInstanceAsync(id, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task A_client_that_disconnects_cannot_abandon_a_half_applied_hold()
    {
        await using var db = CreateDb();
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        var (service, _, _) = CreateService(db, enforcer: enforcer);
        var id = await SeedInstanceAsync(db, enabled: true);
        using var request = new CancellationTokenSource();

        await service.SetEnabledAsync(Guid.NewGuid(), id, false, request.Token);

        await enforcer.Received(1).EnforceInstanceAsync(id, Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
    }

    [Fact]
    public async Task Creating_a_disabled_instance_starts_no_plugin_and_leaves_its_workloads_to_the_enforcer_to_hold()
    {
        await using var db = CreateDb();
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        enforcer.MaterializeAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeResult(
                Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Materialized));
        var instances = Substitute.For<IPluginInstanceManager>();
        var (service, _, _) = CreateService(db, enforcer: enforcer, instances: instances,
            lifecycle: Substitute.For<IWorkloadLifecycleService>());

        var created = await service.CreateInstanceAsync(Guid.NewGuid(),
            new CreatePluginInstanceRequest(TypeId, "Adapter", false, new Dictionary<string, string>()), CancellationToken.None);

        await instances.DidNotReceiveWithAnyArgs().StartInstanceAsync(default, default);
        await enforcer.Received(1).MaterializeAsync(created.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), false, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.NotAccepted)]
    [InlineData(Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Refused)]
    public async Task A_create_whose_parameters_consent_does_not_cover_is_refused_before_anything_is_created(
        Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome outcome)
    {
        await using var db = CreateDb();
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        enforcer.JudgeInstallAsync(TypeId, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeResult(outcome, "'adapter': device /dev/ttyUSB1")
            {
                Uncovered = ["'adapter': device /dev/ttyUSB1"],
            });
        var (service, _, _) = CreateService(db, enforcer: enforcer, lifecycle: Substitute.For<IWorkloadLifecycleService>());

        var act = () => service.CreateInstanceAsync(Guid.NewGuid(), Request("ref:home-vault:app/adapter#API_KEY"), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<PluginWorkloadConsentNotCoveredException>()).Which;
        refusal.PluginTypeId.Should().Be(TypeId);
        (await db.PluginInstances.CountAsync()).Should().Be(0);
        await enforcer.DidNotReceiveWithAnyArgs().MaterializeAsync(default, default!, default, default);
    }

    [Fact]
    public async Task A_create_whose_parameters_consent_covers_materializes_them()
    {
        await using var db = CreateDb();
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        enforcer.JudgeInstallAsync(TypeId, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeResult(
                Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Materialized));
        var (service, _, _) = CreateService(db, enforcer: enforcer, lifecycle: Substitute.For<IWorkloadLifecycleService>());

        var created = await service.CreateInstanceAsync(Guid.NewGuid(), Request("ref:home-vault:app/adapter#API_KEY"), CancellationToken.None);

        await enforcer.Received(1).MaterializeAsync(
            created.Id, Arg.Is<IReadOnlyDictionary<string, string?>>(values => values.ContainsKey("API_KEY")), true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_workload_hold_does_not_fail_the_enable_change()
    {
        await using var db = CreateDb();
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        enforcer.EnforceInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("boom")));
        var (service, _, _) = CreateService(db, enforcer: enforcer);
        var id = await SeedInstanceAsync(db, enabled: true);

        var response = await service.SetEnabledAsync(Guid.NewGuid(), id, false, CancellationToken.None);

        response.Id.Should().Be(id);
        (await db.PluginInstances.SingleAsync()).IsEnabled.Should().BeFalse();
    }

    internal static async Task<Guid> SeedInstanceAsync(ReeveDbContext db, bool enabled)
    {
        var instance = new PluginInstance(Guid.NewGuid(), TypeId, "Adapter", enabled, DateTimeOffset.UnixEpoch);
        db.PluginInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private sealed class OneAtATimeAuditWriter : IAuditWriter
    {
        private readonly object gate = new();
        private readonly List<Reeve.Application.Auditing.AuditEntry> written = [];
        private TaskCompletionSource? firstHold;
        private bool returned;
        private int active;
        private int entered;

        public bool OverlapObserved { get; private set; }
        public bool FirstWriteHeld { get; private set; }
        public IReadOnlyList<Reeve.Application.Auditing.AuditEntry> Written => written;

        public void CallerReturned()
        {
            TaskCompletionSource? hold;
            lock (gate)
            {
                returned = true;
                hold = firstHold;
            }

            hold?.TrySetResult();
        }

        public async Task WriteAsync(Reeve.Application.Auditing.AuditEntry entry, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource? hold = null;
            TaskCompletionSource? release = null;
            lock (gate)
            {
                if (++active > 1) OverlapObserved = true;
                if (++entered == 1 && !returned)
                {
                    hold = firstHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    FirstWriteHeld = true;
                }
                else
                    release = firstHold;
            }

            release?.TrySetResult();
            if (hold is not null) await hold.Task;
            lock (gate) written.Add(entry);
            Interlocked.Decrement(ref active);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_never_fills_a_declared_default_into_a_field_a_config_host_token_reads(bool hostToken)
    {
        await using var db = CreateDb();
        var schema = new[] { new PluginConfigField("OnvifHost", "ONVIF address", PluginConfigFieldType.Text, true, false, "camera.example", null) };
        var (service, _, settings) = CreateService(db, schema,
            requestedHosts: hostToken ? ["config:OnvifHost:host"] : ["*.vendor.example"]);

        var act = () => service.CreateInstanceAsync(Guid.NewGuid(), Request("ref:home-vault:app/adapter#API_KEY"), CancellationToken.None);

        if (hostToken)
        {
            (await act.Should().ThrowAsync<PluginRequiredFieldsMissingException>()).Which.MissingFields.Should().Equal("OnvifHost");
            (await db.PluginInstances.CountAsync()).Should().Be(0);
        }
        else
        {
            var created = await act();
            (await settings.GetInstanceConfigAsync(created.Id))["OnvifHost"].Should().Be("camera.example");
        }
    }

    private static CreatePluginInstanceRequest Request(string value) => new(
        TypeId, "Adapter", false, new Dictionary<string, string>(),
        DeploymentParameters: new Dictionary<string, string?> { ["API_KEY"] = value });

    internal static ReeveDbContext CreateDb() => new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    internal static (PluginManagementService Service, IWorkloadDeploymentContextSource Source, IntegrationSettingsStore Settings) CreateService(
        ReeveDbContext db, IReadOnlyCollection<PluginConfigField>? schema = null, IAuditWriter? auditWriter = null,
        Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? enforcer = null,
        IPluginInstanceManager? instances = null,
        IWorkloadLifecycleService? lifecycle = null,
        IReadOnlyCollection<string>? requestedHosts = null,
        bool factoryLoaded = true,
        Reeve.Application.Workloads.IWorkloadProviderSwitchGate? switchGate = null)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.RequestedHosts.Returns(requestedHosts ?? Array.Empty<string>());
        factory.PluginTypeId.Returns(TypeId);
        factory.DisplayName.Returns("External plugin");
        factory.Description.Returns("test fixture");
        factory.Category.Returns(PluginCategory.Input);
        factory.DeploymentManifestJson.Returns((string?)null);
        factory.ConfigurationSchema.Returns(schema ?? Array.Empty<PluginConfigField>());
        var source = Substitute.For<IWorkloadDeploymentContextSource>();
        var deployment = Reeve.Workloads.Manifest.DeploymentManifestParser.Parse(
            System.Text.Json.JsonDocument.Parse(ManifestJson).RootElement,
            Reeve.Infrastructure.Workloads.Extension.ReeveManifestExtensionValidator.Registered, out var errors);
        errors.Should().BeEmpty();
        source.GetForGroupAsync(TypeId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<WorkloadDeploymentContext?>(new() { GroupId = TypeId, Deployment = deployment }));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("home-vault");
        provider.AllowedPrefixes.Returns(["app/adapter"]);
        var providers = new SecretProviderRegistry([provider]);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        var updateLockProvider = Substitute.For<IClusterMutexProvider>();
        var updateLock = Substitute.For<IClusterMutex>();
        updateLock.IsValidAsync(Arg.Any<CancellationToken>()).Returns(true);
        updateLockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(updateLock);
        var instanceManager = instances ?? Substitute.For<IPluginInstanceManager>();
        instanceManager.GetHealth(Arg.Any<Guid>()).Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UnixEpoch));
        instanceManager.GetHealthSnapshot(Arg.Any<Guid>()).ReturnsForAnyArgs(new Reeve.Infrastructure.Plugins.PluginRuntimeHealthSnapshot(
            PluginHealthStatus.Unknown, null, null, 0, null, null, TypeId));
        var settings = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db,
            DataProtectionProvider.Create(nameof(PluginManagementServiceSecretParameterPolicyTests)),
            NullLogger<IntegrationSettingsStore>.Instance);
        var service = new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(factoryLoaded ? new Dictionary<string, IPluginFactory> { [TypeId] = factory } : new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            providers,
            instanceManager,
            Substitute.For<IPluginAssemblyChangeStore>(),
            auditWriter ?? Substitute.For<IAuditWriter>(),
            settings,
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new()),
            HostModuleStore.ConsentStore(db),
            HostModuleStore.InstanceRepository(db),
            HostModuleStore.Context(db),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: enforcer,
            workloadLifecycle: lifecycle,
            replicaIdentity: Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()),
            distributedLockProvider: updateLockProvider,
            pluginHealthView: TestPluginHealth.Local(instanceManager),
            workloadDeploymentContextSource: source,
            secretReferenceOptions: new StaticOptionsMonitor<SecretReferenceOptions>(new() { RequireReferences = true }), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            lifecycleWriter: new InMemoryLifecycleWriter(db),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: switchGate ?? NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(instanceManager));
        return (service, source, settings);
    }

    private sealed class InMemoryLifecycleWriter(ReeveDbContext db) : IPluginInstanceLifecycleWriter
    {
        public Task<bool> MarkDeletionAsync(Guid instanceId, string holder, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> ClearDeletionMarkAsync(Guid instanceId, string holder, string? priorMark, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> BeginDeletingAsync(Guid instanceId, string holder, DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> RecordDeletionCauseAsync(Guid instanceId, string cause, string holder, DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();

        public Task EnableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct) => SetAsync(instanceId, true, now, ct);

        public Task DisableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct) => SetAsync(instanceId, false, now, ct);

        private async Task SetAsync(Guid instanceId, bool enabled, DateTimeOffset now, CancellationToken ct)
        {
            (await db.PluginInstances.SingleAsync(row => row.Id == instanceId, ct)).SetEnabled(enabled, now);
            await db.SaveChangesAsync(ct);
        }
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
