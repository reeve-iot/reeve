using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Testing;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class DevicePassthroughConsentUpgradeTests : IDisposable
{
    private const string ModuleId = "acme.zwave";
    private const string OtherModuleId = "acme.other";
    private const string WorkloadId = "zwave";
    private const string DeviceParameter = "serialDevice";
    private static readonly DateTimeOffset At = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Approver = new("44444444-4444-4444-4444-444444444444");

    private static readonly WorkloadManifest DeviceManifest = Manifest(new WorkloadPrivileges
    {
        Devices = [new WorkloadDevice { Parameter = DeviceParameter }],
    });

    private static readonly WorkloadManifest RootManifest = Manifest(new WorkloadPrivileges { RunAsRoot = true });

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly ConsentStoreDouble consent = new();
    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadReconcileInputsProvider inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
    private readonly IWorkloadLifecycleService lifecycle = Substitute.For<IWorkloadLifecycleService>();
    private readonly IActiveWorkloadIntentProvider intents = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();
    private readonly IDeploymentCapabilities capabilities = Substitute.For<IDeploymentCapabilities>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly ServiceProvider engine;

    public DevicePassthroughConsentUpgradeTests()
    {
        intents.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Guid?)null);
        capabilities.IsOn(Arg.Any<CapabilitySwitch>()).Returns(true);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkloadEngineForTest(new ConfigurationBuilder().Build());
        services.AddSingleton(rows);
        services.AddSingleton(inputs);
        engine = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        engine.Dispose();
        db.Dispose();
    }

    public static TheoryData<WorkloadProviderDescriptor, bool> Providers => new()
    {
        { KubernetesProvider.Descriptor, true },
        { DockerProvider.Descriptor, false },
    };

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_bound_device_consented_before_the_upgrade_is_held_where_its_provider_needs_privileged_mode(
        WorkloadProviderDescriptor provider, bool held)
    {
        var instanceId = SeedType(ModuleId, provider, ["/dev/ttyUSB0"]).Single();

        await Enforcer().EnforceInstanceAsync(instanceId, default);

        if (held)
        {
            await lifecycle.Received(1).SuspendAsync(instanceId, Arg.Any<CancellationToken>());
            await lifecycle.DidNotReceive().ResumeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        }
        else
        {
            await lifecycle.DidNotReceive().SuspendAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Reading_names_the_workload_whose_consent_no_longer_covers_it(WorkloadProviderDescriptor provider, bool held)
    {
        SeedType(ModuleId, provider, ["/dev/ttyUSB0"]);

        var response = await Renewal().ReadAsync(ModuleId, default);

        if (held)
        {
            var workload = response.Workloads.Should().ContainSingle().Subject;
            workload.WorkloadId.Should().Be(WorkloadId);
            workload.Privileges.Select(item => item.Code).Should().Contain("privileged");
            workload.ReinstallReason.Should().BeNull();
            response.Renewable.Should().BeTrue();
            response.RequiresPrivilegedInstall.Should().BeTrue();
            response.RequirementsFingerprint.Should().NotBeNull();
        }
        else
        {
            response.Workloads.Should().BeEmpty();
            response.RequirementsFingerprint.Should().BeNull();
        }
    }

    [Fact]
    public async Task Consenting_again_records_the_privileged_mode_audits_it_and_resumes_every_instance_of_the_type()
    {
        var instanceIds = SeedType(ModuleId, KubernetesProvider.Descriptor, ["/dev/ttyUSB0", "/dev/ttyACM0"]);
        var reviewed = await Renewal().ReadAsync(ModuleId, default);

        var response = await Renewal().RenewAsync(Approver, ModuleId, reviewed.RequirementsFingerprint!, default);

        response.Workloads.Should().BeEmpty();
        var recorded = consent.Recorded(ModuleId);
        recorded.Privileged.Should().BeTrue();
        recorded.DevicePaths.Should().BeEquivalentTo("/dev/ttyUSB0", "/dev/ttyACM0");
        foreach (var instanceId in instanceIds)
        {
            await lifecycle.Received(1).ResumeAsync(instanceId, Arg.Any<CancellationToken>());
        }

        await lifecycle.DidNotReceive().SuspendAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        var renewed = Audited("plugin.workload_consent.renewed").Should().ContainSingle().Subject;
        Metadata(renewed).GetProperty("workloads")[0].GetProperty("recorded").GetProperty("Privileged").GetBoolean()
            .Should().BeTrue();
    }

    [Fact]
    public async Task Consenting_for_one_type_leaves_another_types_consent_and_instances_alone()
    {
        SeedType(ModuleId, KubernetesProvider.Descriptor, ["/dev/ttyUSB0"]);
        var otherInstance = SeedType(OtherModuleId, KubernetesProvider.Descriptor, ["/dev/ttyACM0"]).Single();
        var reviewed = await Renewal().ReadAsync(ModuleId, default);

        await Renewal().RenewAsync(Approver, ModuleId, reviewed.RequirementsFingerprint!, default);

        consent.Recorded(OtherModuleId).Privileged.Should().BeFalse();
        consent.WidenedModules.Should().Equal(ModuleId);
        await lifecycle.DidNotReceive().ResumeAsync(otherInstance, Arg.Any<CancellationToken>());
        (await Renewal().ReadAsync(OtherModuleId, default)).Workloads.Should().ContainSingle();
    }

    [Fact]
    public async Task Consent_reviewed_under_other_requirements_is_refused_and_records_nothing()
    {
        SeedType(ModuleId, KubernetesProvider.Descriptor, ["/dev/ttyUSB0"]);

        var act = () => Renewal().RenewAsync(Approver, ModuleId, "fp-of-another-review", default);

        (await act.Should().ThrowAsync<WorkloadConsentRenewalRefusedException>())
            .Which.Code.Should().Be(WorkloadConsentRenewalRefusedException.RequirementsChanged);
        consent.WidenedModules.Should().BeEmpty();
        Refusals("plugin.workload_consent.failed").Should().Equal("requirements_changed");
        Refusals("plugin.workload_consent.forbidden").Should().BeEmpty();
        Audited("plugin.workload_consent.renewed").Should().BeEmpty();
    }

    public static TheoryData<Func<WorkloadPrivilegeRequirements, WorkloadPrivilegeRequirements>> ChangesOnlyAReinstallConsentsTo => new()
    {
        recorded => recorded with { Kind = WorkloadKind.SingleNode },
        recorded => recorded with { UnsupportedPodPatchDigest = "sha256:" + new string('b', 64) },
        recorded => recorded with { NetworkMode = WorkloadNetworkMode.HostNetwork },
    };

    [Theory]
    [MemberData(nameof(ChangesOnlyAReinstallConsentsTo))]
    public async Task A_change_only_a_reinstall_consents_to_is_listed_for_a_reinstall_and_refused(
        Func<WorkloadPrivilegeRequirements, WorkloadPrivilegeRequirements> recordedBefore)
    {
        SeedType(ModuleId, KubernetesProvider.Descriptor, ["/dev/ttyUSB0"], recordedBefore);
        var reviewed = await Renewal().ReadAsync(ModuleId, default);

        var act = () => Renewal().RenewAsync(Approver, ModuleId, reviewed.RequirementsFingerprint!, default);

        reviewed.Renewable.Should().BeFalse();
        reviewed.Workloads.Should().ContainSingle().Which.ReinstallReason.Should().NotBeNull();
        (await act.Should().ThrowAsync<WorkloadConsentRenewalRefusedException>())
            .Which.Code.Should().Be(WorkloadConsentRenewalRefusedException.ReinstallRequired);
        consent.WidenedModules.Should().BeEmpty();
        Refusals("plugin.workload_consent.failed").Should().Equal("reinstall_required");
        Refusals("plugin.workload_consent.forbidden").Should().BeEmpty();
    }

    [Fact]
    public async Task Consenting_without_workloads_approve_records_nothing_and_audits_the_refusal()
    {
        SeedType(ModuleId, KubernetesProvider.Descriptor, ["/dev/ttyUSB0"]);
        var reviewed = await Renewal().ReadAsync(ModuleId, default);
        authorization.EnsurePermissionAsync(Approver, PermissionCodes.WorkloadsApprove, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PermissionDeniedException(PermissionCodes.WorkloadsApprove));

        var act = () => Renewal().RenewAsync(Approver, ModuleId, reviewed.RequirementsFingerprint!, default);

        await act.Should().ThrowAsync<PermissionDeniedException>();
        consent.WidenedModules.Should().BeEmpty();
        Refusals("plugin.workload_consent.forbidden").Should().Equal("workloads_approve_required");
        Refusals("plugin.workload_consent.failed").Should().BeEmpty();
        await lifecycle.DidNotReceive().ResumeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task With_plugin_install_off_consenting_is_refused_before_the_permission_is_asked_and_records_nothing()
    {
        SeedType(ModuleId, KubernetesProvider.Descriptor, ["/dev/ttyUSB0"]);
        var reviewed = await Renewal().ReadAsync(ModuleId, default);
        capabilities.IsOn(CapabilitySwitches.PluginInstall).Returns(false);

        var act = () => Renewal().RenewAsync(Approver, ModuleId, reviewed.RequirementsFingerprint!, default);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");
        await authorization.DidNotReceiveWithAnyArgs().EnsurePermissionAsync(default, default!, default);
        consent.WidenedModules.Should().BeEmpty();
        await lifecycle.DidNotReceive().ResumeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    public static TheoryData<bool> PrivilegedOrBaseline => new() { true, false };

    [Theory]
    [MemberData(nameof(PrivilegedOrBaseline))]
    public async Task With_privileged_install_off_consent_is_refused_exactly_when_the_read_says_it_needs_it(bool device)
    {
        if (device)
        {
            SeedType(ModuleId, KubernetesProvider.Descriptor, ["/dev/ttyUSB0"]);
        }
        else
        {
            SeedType(ModuleId, KubernetesProvider.Descriptor, [null], recorded => recorded with { RunAsRoot = false }, RootManifest);
        }

        capabilities.IsOn(CapabilitySwitches.PrivilegedInstall).Returns(false);
        var reviewed = await Renewal().ReadAsync(ModuleId, default);

        var act = () => Renewal().RenewAsync(Approver, ModuleId, reviewed.RequirementsFingerprint!, default);

        reviewed.Workloads.Should().ContainSingle();
        reviewed.RequiresPrivilegedInstall.Should().Be(device);
        if (device)
        {
            await act.Should().ThrowAsync<CapabilitySwitchedOffException>();
            consent.WidenedModules.Should().BeEmpty();
        }
        else
        {
            await act.Should().NotThrowAsync();
            consent.WidenedModules.Should().Equal(ModuleId);
        }
    }

    [Fact]
    public async Task Nothing_is_audited_as_renewed_when_the_grant_is_gone_before_it_is_recorded()
    {
        SeedType(ModuleId, KubernetesProvider.Descriptor, ["/dev/ttyUSB0"]);
        var reviewed = await Renewal().ReadAsync(ModuleId, default);
        consent.LoseGrantOnWiden = true;

        await Renewal().RenewAsync(Approver, ModuleId, reviewed.RequirementsFingerprint!, default);

        Audited("plugin.workload_consent.renewed").Should().BeEmpty();
        await lifecycle.DidNotReceive().ResumeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static WorkloadManifest Manifest(WorkloadPrivileges privileges) => new()
    {
        Id = WorkloadId,
        DisplayName = "Z-Wave",
        Image = new WorkloadImage { Ref = "reg/zwave", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.Service,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
        Parameters = [new WorkloadParameter { Name = DeviceParameter, Type = WorkloadParameterType.DevicePath }],
        Privileges = privileges,
    };

    private IReadOnlyList<AuditEntry> Audited(string action) => audit.ReceivedCalls()
        .Select(call => call.GetArguments()[0])
        .OfType<AuditEntry>()
        .Where(entry => entry.Action == action)
        .ToList();

    private IReadOnlyList<string> Refusals(string action) => Audited(action)
        .Select(entry => Metadata(entry).GetProperty("reason").GetString()!)
        .ToList();

    private static JsonElement Metadata(AuditEntry entry) => JsonSerializer.SerializeToElement(entry.Metadata);

    private WorkloadConsentEnforcer Enforcer() => new(
        db,
        consent,
        engine.GetRequiredService<IWorkloadRequirementsService>(),
        lifecycle,
        rows,
        inputs,
        intents,
        Substitute.For<IWorkloadProviderSwitchGate>(),
        new AttachmentPinBuilder(),
        Substitute.For<Reeve.Workloads.Abstractions.IWorkloadDiagnosticsSinkFactory>(),
        Substitute.For<Reeve.Application.Alerts.IOpenAlertReader>(),
        NullLogger<WorkloadConsentEnforcer>.Instance);

    private WorkloadConsentRenewalService Renewal()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);
        return new WorkloadConsentRenewalService(
            db,
            consent,
            engine.GetRequiredService<IWorkloadRequirementsService>(),
            rows,
            inputs,
            Enforcer(),
            authorization,
            capabilities,
            audit,
            Substitute.For<IClusterBus>(),
            clock,
            NullLogger<WorkloadConsentRenewalService>.Instance);
    }

    private IReadOnlyList<Guid> SeedType(
        string moduleId,
        WorkloadProviderDescriptor provider,
        IReadOnlyList<string?> devicePerInstance,
        Func<WorkloadPrivilegeRequirements, WorkloadPrivilegeRequirements>? recordedBefore = null,
        WorkloadManifest? manifest = null)
    {
        manifest ??= DeviceManifest;
        var instanceIds = new List<Guid>();
        var consentedBefore = new List<WorkloadPrivilegeRequirements>();
        foreach (var (device, index) in devicePerInstance.Select((device, index) => (device, index)))
        {
            var instanceId = Guid.NewGuid();
            db.PluginInstances.Add(new PluginInstance(instanceId, moduleId, $"Instance {index}", true, At.AddMinutes(index)));
            instanceIds.Add(instanceId);

            var resolved = new Dictionary<string, string?>(StringComparer.Ordinal) { [DeviceParameter] = device };
            var bound = resolved.Where(entry => entry.Value is not null)
                .ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.Ordinal);
            consentedBefore.Add(WorkloadPrivilegeRequirements.FromWorkload(manifest, bound));

            var row = WorkloadInstance.Create(Guid.NewGuid(), instanceId, moduleId, WorkloadId, At);
            row.SetProvider(provider.Id, At);
            row.SetResolvedParameters(resolved, At);
            rows.GetByIdAsync(row.Id, Arg.Any<CancellationToken>()).Returns(row);
            rows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([row]));
            inputs.GetInputsAsync(row, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
            {
                WorkloadManifest = manifest,
                ResolvedParameters = resolved,
                Settings = new WorkloadOrchestratorSettings(),
                Bootstrap = new WorkloadBootstrapContext { InstanceId = instanceId, SecretName = "reeve-wl-secret" },
                EffectiveProvider = provider,
                Namer = DefaultWorkloadResourceNamer.Instance,
            }));
        }

        db.SaveChanges();
        var recorded = consentedBefore.Aggregate((left, right) => left with
        {
            DevicePaths = left.DevicePaths.Union(right.DevicePaths, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal),
        });
        consent.Seed(moduleId, (recordedBefore ?? (requirements => requirements))(recorded));
        return instanceIds;
    }

    private sealed class ConsentStoreDouble : IDeploymentConsentStore
    {
        private readonly Dictionary<string, (Guid SourceId, ConsentedDeploymentProfile Profile)> recorded =
            new(StringComparer.OrdinalIgnoreCase);

        public List<string> WidenedModules { get; } = [];

        public bool LoseGrantOnWiden { get; set; }

        public void Seed(string moduleId, WorkloadPrivilegeRequirements requirements)
            => recorded[moduleId] = (Guid.NewGuid(), new ConsentedDeploymentProfile(
                new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { [WorkloadId] = requirements }));

        public WorkloadPrivilegeRequirements Recorded(string moduleId) => recorded[moduleId].Profile.Workloads[WorkloadId];

        public Task<PluginGrant?> GetEffectiveGrantAsync(string moduleId, CancellationToken cancellationToken)
        {
            if (!recorded.TryGetValue(moduleId, out var entry)) return Task.FromResult<PluginGrant?>(null);
            var grant = new PluginGrant(entry.SourceId, moduleId, [PluginPermissions.WorkloadsDeploy], [], [], At, installedVersion: "1.0.0");
            grant.SetConsentedProfile(entry.Profile, At);
            return Task.FromResult<PluginGrant?>(grant);
        }

        public Task<ConsentedDeploymentProfile?> GetProfileAsync(Guid sourceId, string moduleId, CancellationToken cancellationToken)
            => Task.FromResult(recorded.TryGetValue(moduleId, out var entry) && entry.SourceId == sourceId ? entry.Profile : null);

        public Task<bool> WidenProfileAsync(
            Guid sourceId, string moduleId, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required,
            DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
        {
            if (LoseGrantOnWiden) recorded.Remove(moduleId);
            if (!recorded.TryGetValue(moduleId, out var entry) || entry.SourceId != sourceId)
            {
                return Task.FromResult(false);
            }

            WidenedModules.Add(moduleId);
            var merged = new Dictionary<string, WorkloadPrivilegeRequirements>(entry.Profile.Workloads, StringComparer.Ordinal);
            foreach (var (workloadId, requirements) in required)
            {
                merged[workloadId] = requirements;
            }

            recorded[moduleId] = (sourceId, entry.Profile with { Workloads = merged });
            return Task.FromResult(true);
        }

        public Task<bool> SetProfileAsync(
            Guid sourceId, string moduleId, ConsentedDeploymentProfile? profile, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<bool> RecordAttachmentNamesAsync(
            Guid sourceId, string moduleId, IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames,
            DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task RemoveAsync(string moduleId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
