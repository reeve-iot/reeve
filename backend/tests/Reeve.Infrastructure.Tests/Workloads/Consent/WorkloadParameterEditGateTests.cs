using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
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
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Core;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Domain.Network;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class WorkloadParameterEditGateTests : IDisposable
{
    private const string ModuleId = "acme.zwave";
    private const string WorkloadId = "controller";
    private const string Fingerprint = "fp-edit";
    private const string AttachmentName = "iot-macvlan";
    private const string ProductionLanAttachment = "prod-lan-macvlan";

    private static readonly DateTimeOffset At = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid SourceId = new("33333333-3333-3333-3333-333333333333");

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadReconcileInputsProvider inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
    private readonly IActiveWorkloadIntentProvider intents = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IWorkloadRequirementsService requirements = Substitute.For<IWorkloadRequirementsService>();
    private readonly IWorkloadLifecycleService lifecycle = Substitute.For<IWorkloadLifecycleService>();
    private readonly RecordingEditService edits = new();
    private readonly ScriptedEvaluator evaluator = new();
    private readonly ScriptedEnumeration enumeration = new();
    private readonly NetworkAttachmentRig network = new();
    private readonly RecordingAudit audit = new();
    private readonly Reeve.Application.Authorization.IAuthorizationService authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
    private readonly WorkloadParameterSecretCodec secretCodec = new(
        Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("gate-tests"));
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly Reeve.Application.Secrets.ISecretProviderRegistry secretProviders = Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>();
    private readonly Microsoft.Extensions.Options.IOptionsMonitor<Reeve.Infrastructure.Secrets.SecretReferenceOptions> secretReferenceOptions = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<Reeve.Infrastructure.Secrets.SecretReferenceOptions>>();
    private IDeploymentConsentStore? consentStore;
    private Reeve.Application.Configuration.IDeploymentCapabilities capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All;
    private WorkloadProviderDescriptor provider = KubernetesProvider.Descriptor;

    public WorkloadParameterEditGateTests()
    {
        intents.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Guid?)null);
        secretProviders.Providers.Returns(Array.Empty<Reeve.Application.Secrets.ISecretProvider>());
        secretReferenceOptions.CurrentValue.Returns(new Reeve.Infrastructure.Secrets.SecretReferenceOptions());
        clock.UtcNow.Returns(At);
    }

    public void Dispose() => db.Dispose();

    private WorkloadParameterEditGate Gate()
    {
        var store = consentStore ?? Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db);
        return new(
            db, rows, inputs, intents, requirements, edits, lifecycle, store,
            evaluator, enumeration, NetworkAttachmentRig.Builder(),
            network.DriftReader(),
            audit, authorization, clock, NullLogger<WorkloadParameterEditGate>.Instance, secretProviders, secretCodec, secretReferenceOptions, capabilities,
            new UntransactedWorkloadWrites(), Substitute.For<IWorkloadReconcileNudge>());
    }

    private Task<WorkloadParameterEditGateResult> EditAsync(
        WorkloadInstance instance,
        IReadOnlyDictionary<string, string?> values,
        bool approve = true,
        Guid? actor = null,
        Action? onApproveAsked = null,
        Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
        => Gate().UpdateParametersAsync(
            instance.Id,
            values,
            actor ?? Guid.NewGuid(),
            () =>
            {
                onApproveAsked?.Invoke();
                return Task.FromResult(approve);
            },
            CancellationToken.None,
            caller);

    [Fact]
    public async Task An_unknown_instance_is_not_found_and_nothing_is_asked()
    {
        var asked = false;
        inputs.GetInputsAsync(Arg.Is<WorkloadInstance>(row => row == null), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("no row to read inputs for (test)"));

        var result = await Gate().UpdateParametersAsync(
            Guid.NewGuid(), Values(("logLevel", "debug")), null, () => { asked = true; return Task.FromResult(true); }, default);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.NotFound);
        asked.Should().BeFalse();
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_values_and_the_approval_check_are_required()
    {
        var noValues = () => Gate().UpdateParametersAsync(Guid.NewGuid(), null!, null, () => Task.FromResult(true), default);
        var noApproval = () => Gate().UpdateParametersAsync(Guid.NewGuid(), Values(), null, null!, default);

        await noValues.Should().ThrowAsync<ArgumentNullException>();
        await noApproval.Should().ThrowAsync<ArgumentNullException>();
        await rows.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
    }

    [Fact]
    public async Task An_instance_whose_workload_is_no_longer_declared_is_not_found()
    {
        var instance = SeedDevice();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.NotDeclared);

        var result = await EditAsync(instance, Values(("logLevel", "debug")));

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.NotFound);
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_workload_the_host_refuses_is_a_host_refusal_carrying_the_reason()
    {
        var instance = SeedDevice();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.HostRefused("the host refused (test)"));

        var result = await EditAsync(instance, Values(("logLevel", "debug")));

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.HostRefused);
        result.Error.Should().Be("the host refused (test)");
        edits.Calls.Should().BeEmpty();
        await requirements.DidNotReceiveWithAnyArgs().ForParameterEditAsync(default, default!, default);
    }

    [Fact]
    public async Task Requirements_the_host_refuses_are_a_host_refusal_carrying_the_reason()
    {
        var instance = SeedDevice();
        var asked = false;
        requirements.ForParameterEditAsync(instance.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.HostRefused("the host refused (test)"));

        var result = await EditAsync(instance, Values(("serialPort", "/dev/ttyUSB1")), onApproveAsked: () => asked = true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.HostRefused);
        result.Error.Should().Be("the host refused (test)");
        asked.Should().BeFalse();
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_active_intent_is_a_conflict_before_anyone_is_asked_to_approve()
    {
        var instance = SeedDevice();
        var intentId = Guid.NewGuid();
        intents.GetActiveIntentIdAsync(instance.GroupInstanceId, Arg.Any<CancellationToken>()).Returns(intentId);
        var asked = false;

        var result = await EditAsync(instance, Values(("serialPort", "/dev/ttyUSB1")), onApproveAsked: () => asked = true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Conflict);
        result.ActiveIntentId.Should().Be(intentId);
        asked.Should().BeFalse();
        await requirements.DidNotReceiveWithAnyArgs().ForParameterEditAsync(default, default!, default);
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Requirements_the_library_cannot_find_are_not_found()
    {
        var instance = SeedDevice();
        requirements.ForParameterEditAsync(instance.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.NotFound("gone (test)"));

        var result = await EditAsync(instance, Values(("logLevel", "debug")));

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.NotFound);
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Requirements_that_do_not_resolve_fail_validation_with_the_librarys_reason()
    {
        var instance = SeedDevice();
        requirements.ForParameterEditAsync(instance.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Invalid("serialPort must be under /dev (test)"));

        var result = await EditAsync(instance, Values(("serialPort", "/etc/passwd")));

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ValidationFailed);
        result.Error.Should().Be("serialPort must be under /dev (test)");
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Requirements_that_leave_out_the_edited_workload_fail_validation()
    {
        var instance = SeedDevice();
        requirements.ForParameterEditAsync(instance.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { ["another"] = new() { Kind = WorkloadKind.Service } },
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = Fingerprint,
            }));

        var result = await EditAsync(instance, Values(("logLevel", "debug")));

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ValidationFailed);
        result.Error.Should().Be("The parameter edit cannot be resolved.");
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_edit_within_consent_is_written_without_asking_and_carries_the_judged_fingerprint()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);
        var asked = false;
        var actor = Guid.NewGuid();

        var result = await EditAsync(instance, values, approve: false, actor: actor, onApproveAsked: () => asked = true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        asked.Should().BeFalse("nothing moved beyond what the operator already accepted");
        var call = edits.Calls.Should().ContainSingle().Subject;
        call.InstanceId.Should().Be(instance.Id);
        call.Values.Should().BeSameAs(values, "the edit service receives only the operator's submission and owns stored-value merging");
        call.Actor.Should().Be(actor);
        call.Precondition.RequirementsFingerprint.Should().Be(Fingerprint);
        call.Precondition.AttachmentPins.Should().BeEmpty();
        StoredProfile()!.DevicePaths.Should().Equal("/dev/ttyUSB0");
    }

    [Fact]
    public async Task A_reference_change_without_an_actor_is_refused_before_the_write()
    {
        var instance = SeedDevice();
        var values = Values(("apiPassword", "ref:vault:apps/device#password"));

        var result = await Gate().UpdateParametersAsync(instance.Id, values, actorUserId: null,
            approveAuthorized: () => Task.FromResult(true),
            cancellationToken: CancellationToken.None);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.PermissionDenied);
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_successful_secret_binding_requires_permission_and_records_a_bind_audit()
    {
        var instance = SeedDevice();
        var actor = Guid.NewGuid();
        var values = Values(("apiPassword", "ref:vault:apps/device#password"));
        ConfigureSecretProvider();
        authorization.EnsurePermissionAsync(actor, Reeve.Domain.Permissions.PermissionCodes.SecretsBind,
            Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, actor: actor);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        await authorization.Received(1).EnsurePermissionAsync(actor,
            Reeve.Domain.Permissions.PermissionCodes.SecretsBind, Arg.Any<CancellationToken>());
        var entry = audit.Entries.Should().ContainSingle().Subject;
        entry.Action.Should().Be("secrets.bind");
        entry.ActorUserId.Should().Be(actor);
        entry.EntityId.Should().Be(instance.GroupInstanceId);
        JsonSerializer.Serialize(entry.Metadata).Should().Contain("apiPassword")
            .And.Contain("ref:vault:apps/device#password");
    }

    [Fact]
    public async Task The_requirements_reader_receives_the_operators_partial_submission()
    {
        var instance = SeedDevice();
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        await requirements.Received(1).ForParameterEditAsync(instance.Id,
            Arg.Is<IReadOnlyDictionary<string, string?>>(actual => ReferenceEquals(actual, values)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refused_parameter_write_does_not_audit_a_secret_binding()
    {
        var instance = SeedDevice();
        var actor = Guid.NewGuid();
        var values = Values(("apiPassword", "ref:vault:apps/device#password"));
        ConfigureSecretProvider();
        authorization.EnsurePermissionAsync(actor, Reeve.Domain.Permissions.PermissionCodes.SecretsBind,
            Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        edits.Result = new WorkloadParameterEditResult { Outcome = WorkloadParameterEditOutcome.ValidationFailed };
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, actor: actor);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ValidationFailed);
        edits.Calls.Should().ContainSingle();
        audit.Entries.Should().BeEmpty("binding audit follows a successful parameter write");
    }

    [Fact]
    public async Task An_explicit_null_clears_an_optional_parameter_while_retaining_omitted_values()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("logLevel", null));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Should().ContainSingle().Which.Values.Should().BeSameAs(values,
            "explicit null is a submitted clear while omitted values remain the library's merge responsibility");
    }

    [Fact]
    public async Task An_edit_within_consent_leaves_wider_recorded_consent_as_it_was()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()) with
        {
            DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/ttyUSB0", "/dev/ttyACM0" },
        });
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        StoredProfile()!.DevicePaths.Should().BeEquivalentTo("/dev/ttyUSB0", "/dev/ttyACM0");
    }

    [Fact]
    public async Task A_device_path_change_without_approve_is_approval_required_and_nothing_is_written()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ApprovalRequired);
        edits.Calls.Should().BeEmpty();
        enumeration.Calls.Should().Be(0);
        StoredProfile()!.DevicePaths.Should().Equal("/dev/ttyUSB0");
    }

    [Theory]
    [InlineData("device")]
    [InlineData("dbus")]
    [InlineData("host")]
    public async Task Any_resolved_path_that_moves_asks_for_approve_even_when_consent_would_cover_it(string kind)
    {
        var instance = SeedDevice();
        var before = new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode };
        var after = kind switch
        {
            "device" => before with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/ttyUSB1" } },
            "dbus" => before with { DbusPaths = new HashSet<string>(StringComparer.Ordinal) { "/run/dbus" } },
            _ => before with { HostPaths = new HashSet<string>(StringComparer.Ordinal) { "/srv/media" } },
        };
        SeedGrant(before with
        {
            DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/ttyUSB1" },
            DbusPaths = new HashSet<string>(StringComparer.Ordinal) { "/run/dbus" },
            HostPaths = new HashSet<string>(StringComparer.Ordinal) { "/srv/media" },
        });
        ScriptEdit(instance, before, after);

        var result = await EditAsync(instance, Values(("logLevel", "debug")), approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ApprovalRequired);
        edits.Calls.Should().BeEmpty();
    }

    private void SwitchPrivilegedInstallOff()
        => capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(
            Reeve.Application.Configuration.CapabilitySwitches.PrivilegedInstall);

    private void SwitchWorkloadOperationsOff()
        => capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(
            Reeve.Application.Configuration.CapabilitySwitches.WorkloadOperations);

    [Fact]
    public async Task Any_edit_is_refused_before_the_row_is_read_while_workload_operations_is_switched_off()
    {
        SwitchWorkloadOperationsOff();
        var instance = SeedDevice();

        var act = () => EditAsync(instance, Values(("logLevel", "debug")), approve: true);

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("workload-operations");
        await rows.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_system_edit_passes_while_workload_operations_is_switched_off()
    {
        SwitchWorkloadOperationsOff();
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(
            instance, values, approve: true, caller: Reeve.Application.Configuration.CapabilityCaller.System);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
    }

    [Fact]
    public async Task A_device_path_change_is_refused_before_anyone_is_asked_while_privileged_install_is_switched_off()
    {
        SwitchPrivilegedInstallOff();
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);
        var asked = false;

        var act = () => EditAsync(instance, values, approve: true, onApproveAsked: () => asked = true);

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("privileged-install");
        asked.Should().BeFalse();
        edits.Calls.Should().BeEmpty();
        StoredProfile()!.DevicePaths.Should().Equal("/dev/ttyUSB0");
    }

    [Fact]
    public async Task A_device_path_change_is_approved_while_privileged_install_is_on()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
    }

    [Fact]
    public async Task A_system_device_path_change_passes_while_privileged_install_is_switched_off()
    {
        SwitchPrivilegedInstallOff();
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(
            instance, values, approve: true, caller: Reeve.Application.Configuration.CapabilityCaller.System);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
    }

    [Fact]
    public async Task An_approved_edit_that_stays_inside_the_baseline_is_written_while_privileged_install_is_switched_off()
    {
        SwitchPrivilegedInstallOff();
        var instance = SeedDevice();
        var before = new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode };
        var after = before with { DbusPaths = new HashSet<string>(StringComparer.Ordinal) { "/run/dbus" } };
        SeedGrant(before);
        ScriptEdit(instance, before, after);

        var result = await EditAsync(instance, Values(("logLevel", "debug")), approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
    }

    [Fact]
    public async Task A_workload_with_no_requirements_before_the_edit_asks_for_approve()
    {
        var instance = SeedDevice();
        var same = RequirementsOf(DeviceManifest(), DeviceParameters());
        SeedGrant(same);
        ScriptEdit(instance, before: null, after: same);

        var result = await EditAsync(instance, Values(("logLevel", "debug")), approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ApprovalRequired);
    }

    [Fact]
    public async Task An_edit_beyond_recorded_consent_asks_for_approve_although_no_path_moved()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()) with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) });
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ApprovalRequired);
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_approved_edit_beyond_consent_records_what_it_now_needs()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()) with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) });
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        StoredProfile()!.DevicePaths.Should().Equal("/dev/ttyUSB0");
    }

    [Fact]
    public async Task An_edit_beyond_an_applications_consent_asks_for_approve_and_writes_nothing()
    {
        var instance = SeedApplicationRow(RequirementsOf(DeviceManifest(), DeviceParameters()) with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) });
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ApprovalRequired);
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_approved_edit_of_an_application_records_its_consent_on_the_application()
    {
        var instance = SeedApplicationRow(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        var application = db.WorkloadApplications.AsNoTracking().Single();
        application.ConsentedProfile.Workloads[WorkloadId].DevicePaths.Should().Equal("/dev/ttyUSB1");
        application.UpdatedAtUtc.Should().Be(At);
        db.PluginGrants.Should().BeEmpty();
    }

    [Fact]
    public async Task With_no_recorded_consent_only_a_path_change_asks_and_nothing_is_recorded()
    {
        var instance = SeedDevice();
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);
        var asked = false;

        var result = await EditAsync(instance, values, approve: false, onApproveAsked: () => asked = true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        asked.Should().BeFalse("enforcement holds a module with no consent; the edit has nothing to widen");
        db.PluginGrants.Should().BeEmpty();
    }

    [Fact]
    public async Task An_approved_path_change_records_the_new_requirements_for_this_workload_only()
    {
        var instance = SeedDevice();
        var other = new WorkloadPrivilegeRequirements { Kind = WorkloadKind.Service, Privileged = true };
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()), others: ("bridge", other));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        StoredProfile()!.DevicePaths.Should().Equal("/dev/ttyUSB1");
        StoredGrant().ConsentedProfile!.Workloads["bridge"].Should().BeEquivalentTo(other);
        StoredGrant().UpdatedAtUtc.Should().Be(At);
    }

    [Fact]
    public async Task An_approved_path_change_keeps_the_path_of_a_sibling_instance_the_recorded_consent_covers()
    {
        var instance = SeedDevice();
        var siblingPath = RequirementsOf(DeviceManifest(), Values(("serialPort", "/dev/ttyUSB2"), ("logLevel", "info")));
        SeedSibling(siblingPath);
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()) with
        {
            DevicePaths = new HashSet<string>(["/dev/ttyUSB0", "/dev/ttyUSB2"], StringComparer.Ordinal),
        });
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        StoredProfile()!.DevicePaths.Should().BeEquivalentTo(["/dev/ttyUSB1", "/dev/ttyUSB2"]);
        StoredProfile()!.Covers(siblingPath, out _).Should().BeTrue();
    }

    [Fact]
    public async Task An_approved_path_change_does_not_consent_for_a_sibling_the_recorded_consent_does_not_cover()
    {
        var instance = SeedDevice();
        SeedSibling(RequirementsOf(DeviceManifest(), Values(("serialPort", "/dev/ttyUSB9"), ("logLevel", "info"))));
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        StoredProfile()!.DevicePaths.Should().Equal("/dev/ttyUSB1");
    }

    [Fact]
    public async Task An_approved_path_change_on_a_grant_that_no_longer_permits_deployment_records_nothing_on_it()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()), permitsDeployment: false);
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success, "revocation gates the consent record, not the write");
        StoredProfile()!.DevicePaths.Should().Equal("/dev/ttyUSB0");
    }

    [Theory]
    [InlineData(WorkloadParameterEditOutcome.NotFound, WorkloadParameterEditGateOutcome.NotFound)]
    [InlineData(WorkloadParameterEditOutcome.Conflict, WorkloadParameterEditGateOutcome.Conflict)]
    [InlineData(WorkloadParameterEditOutcome.ValidationFailed, WorkloadParameterEditGateOutcome.ValidationFailed)]
    [InlineData(WorkloadParameterEditOutcome.PreconditionFailed, WorkloadParameterEditGateOutcome.PreconditionFailed)]
    [InlineData(WorkloadParameterEditOutcome.HostRefused, WorkloadParameterEditGateOutcome.HostRefused)]
    public async Task A_write_the_library_refuses_is_reported_as_it_said_and_records_no_consent(
        WorkloadParameterEditOutcome refused, WorkloadParameterEditGateOutcome expected)
    {
        var instance = SeedAttached();
        instance.PinAttachment(PriorPin(), At);
        var intentId = Guid.NewGuid();
        edits.Result = new WorkloadParameterEditResult { Outcome = refused, ActiveIntentId = intentId, Error = "refused (test)" };
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Should().Be(new WorkloadParameterEditGateResult(expected, intentId, "refused (test)"));
        StoredProfile()!.NetworkMode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Fact]
    public async Task An_edit_that_loses_the_write_race_to_the_reconciler_is_re_applied_on_the_reloaded_row()
    {
        var instance = SeedAttached();
        instance.PinAttachment(PriorPin(), At);
        var reloaded = CopyOf(instance, row => row.SetAppliedSpecHash("written-by-the-reconciler", At));
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(reloaded);
        edits.LostRaces = 1;
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Should().HaveCount(2, "the lost attempt wrote nothing, so the edit is sent again");
        await rows.Received(1).ReloadAsync(instance.Id, Arg.Any<CancellationToken>());
        await lifecycle.Received(1).PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_edit_is_not_re_applied_over_a_row_whose_parameters_another_operator_changed()
    {
        var instance = SeedAttached();
        instance.PinAttachment(PriorPin(), At);
        var reloaded = CopyOf(instance, row => row.SetResolvedParameters(
            new Dictionary<string, string?>(row.GetResolvedParameters()) { ["logLevel"] = "debug" }, At));
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(reloaded);
        edits.LostRaces = 1;
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.PreconditionFailed);
        edits.Calls.Should().ContainSingle("the judgement was made on a row that has since changed, so nothing is written");
        StoredProfile()!.NetworkMode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Fact]
    public async Task An_edit_is_not_re_applied_over_a_row_whose_network_pin_another_operator_moved()
    {
        var instance = SeedAttached();
        var reloaded = CopyOf(instance, row => row.PinAttachment(PriorPin(), At));
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(reloaded);
        edits.LostRaces = 1;
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.PreconditionFailed);
        edits.Calls.Should().ContainSingle();
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("names")]
    public async Task An_edit_is_not_re_applied_when_a_set_network_pin_changed(string changedField)
    {
        var instance = SeedAttached();
        var changedPin = PriorPin();
        var replacement = changedPin with
        {
            Mode = changedField == "mode" ? WorkloadNetworkMode.Cluster : changedPin.Mode,
            AttachmentNames = changedField == "names" ? ["other-attachment"] : changedPin.AttachmentNames,
        };
        var reloaded = CopyOf(instance, row => row.PinAttachment(replacement, At));
        instance.PinAttachment(changedPin, At);
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(reloaded);
        edits.LostRaces = 1;
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.PreconditionFailed);
        edits.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_conflict_on_another_row_is_not_retried_by_the_gate()
    {
        var instance = SeedAttached();
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, AttachableManifest(), values);
        edits.ConflictEntityId = Guid.NewGuid();
        edits.LostRaces = 1;

        var act = () => EditAsync(instance, values);

        await act.Should().ThrowAsync<WorkloadConcurrencyConflictException>();
        edits.Calls.Should().ContainSingle();
        await rows.DidNotReceive().ReloadAsync(instance.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_edit_that_keeps_losing_the_write_race_reports_a_concurrent_write_and_records_no_consent()
    {
        var instance = SeedAttached();
        instance.PinAttachment(PriorPin(), At);
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        edits.LostRaces = int.MaxValue;
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ConcurrentWrite);
        edits.Calls.Should().HaveCount(WorkloadParameterEditGate.WriteAttempts);
        StoredProfile()!.NetworkMode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Fact]
    public async Task An_edit_whose_row_vanishes_while_it_loses_the_write_race_is_not_found()
    {
        var instance = SeedAttached();
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);
        edits.LostRaces = 1;
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.NotFound);
    }

    [Fact]
    public async Task A_pin_clear_that_loses_the_write_race_is_retried_and_the_edit_still_answers_success()
    {
        var instance = SeedAttached();
        instance.PinAttachment(PriorPin(), At);
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(_ => CopyOf(instance));
        lifecycle.PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException<bool>(new WorkloadConcurrencyConflictException("written by someone else (test)") { EntityId = instance.Id }),
                _ => Task.FromResult(true));
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        await lifecycle.Received(2).PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>());
        StoredProfile()!.NetworkMode.Should().Be(WorkloadNetworkMode.Cluster);
    }

    [Fact]
    public async Task A_pin_clear_stops_when_the_reloaded_pin_is_already_cleared()
    {
        var instance = SeedAttached();
        instance.PinAttachment(PriorPin(), At);
        var reloaded = CopyOf(instance, row => row.PinAttachment(null, At));
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(reloaded);
        lifecycle.PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<bool>(new WorkloadConcurrencyConflictException("written by someone else (test)") { EntityId = instance.Id }));
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        await lifecycle.Received(1).PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>());
        await rows.Received(1).ReloadAsync(instance.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pin_clear_does_not_erase_a_newer_pin()
    {
        var instance = SeedAttached();
        var stalePin = PriorPin();
        instance.PinAttachment(stalePin, At);
        var newerPin = stalePin with { AttachmentNames = [ProductionLanAttachment] };
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(CopyOf(instance, row => row.PinAttachment(newerPin, At)));
        lifecycle.PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<bool>(new WorkloadConcurrencyConflictException("written by someone else (test)") { EntityId = instance.Id }));
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        await lifecycle.Received(1).PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>());
        await rows.Received(1).ReloadAsync(instance.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pin_clear_that_never_lands_is_a_concurrent_write_and_records_no_consent()
    {
        var instance = SeedAttached();
        instance.PinAttachment(PriorPin(), At);
        rows.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(_ => CopyOf(instance));
        lifecycle.PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<bool>(new WorkloadConcurrencyConflictException("written by someone else (test)") { EntityId = instance.Id }));
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ConcurrentWrite);
        await lifecycle.Received(WorkloadParameterEditGate.WriteAttempts).PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>());
        StoredProfile()!.NetworkMode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
    }

    [Fact]
    public async Task A_consent_record_that_fails_is_reported_instead_of_success()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        consentStore = new FaultingConsentStore(Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db), new InvalidOperationException("induced (test)"));
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ConsentNotRecorded);
        result.Error.Should().Be(WorkloadParameterEditGate.ConsentNotRecordedError);
        edits.Calls.Should().ContainSingle();
        StoredProfile()!.DevicePaths.Should().Equal("/dev/ttyUSB0");
    }

    [Fact]
    public async Task Cancellation_while_recording_consent_is_not_swallowed()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        consentStore = new FaultingConsentStore(Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db), new OperationCanceledException());
        var values = Values(("serialPort", "/dev/ttyUSB1"));
        ScriptEdit(instance, DeviceManifest(), values);

        var act = () => EditAsync(instance, values, approve: true);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task An_edit_keeping_the_consented_names_needs_no_approval()
    {
        var instance = SeedAttached();
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, AttachableManifest(), values);
        var asked = false;

        var result = await EditAsync(instance, values, approve: false, onApproveAsked: () => asked = true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        asked.Should().BeFalse("the attachment is the consented one by name; what changed behind it is not judged");
        evaluator.Requests.Should().BeEmpty();
        edits.Calls.Single().Precondition.AttachmentPins[WorkloadId].Should().BeEquivalentTo(
            new { AttachmentNames = new[] { AttachmentName } },
            "the pin is built from the consented names alone");
    }

    [Fact]
    public async Task A_name_change_pins_and_records_the_new_names()
    {
        var instance = SeedAttached();
        evaluator.Script = _ => Satisfied();
        var values = SwapToProductionLan();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Single().Precondition.AttachmentPins[WorkloadId].Should().BeEquivalentTo(new
        {
            AttachmentNames = new[] { ProductionLanAttachment },
        });
        StoredGrant().ConsentedProfile!.AttachmentNames[WorkloadId].Should().Equal(ProductionLanAttachment);
    }

    [Fact]
    public async Task A_name_change_through_the_manifest_slot_alone_pins_and_records_the_slot_name()
    {
        var instance = SeedAttached();
        evaluator.Script = _ => Satisfied();
        var values = Values(
            (WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter, string.Empty),
            ("net.iot", ProductionLanAttachment));
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Single().Precondition.AttachmentPins[WorkloadId].Should().BeEquivalentTo(new
        {
            Mode = WorkloadNetworkMode.OperatorNetwork,
            AttachmentNames = new[] { ProductionLanAttachment },
        });
        StoredGrant().ConsentedProfile!.AttachmentNames[WorkloadId].Should().Equal(ProductionLanAttachment);
    }

    [Fact]
    public async Task An_attachment_swap_without_approve_is_refused_before_any_provider_read()
    {
        var instance = SeedAttached();
        var values = SwapToProductionLan();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ApprovalRequired);
        enumeration.Calls.Should().Be(0);
        evaluator.Requests.Should().BeEmpty();
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_network_mode_change_without_approve_is_refused_even_when_it_narrows()
    {
        var instance = SeedAttached();
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values, approve: false);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ApprovalRequired);
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_edit_that_moves_no_network_evaluates_nothing_and_pins_the_consented_names()
    {
        var instance = SeedAttached();
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, AttachableManifest(), values);
        var asked = false;

        var result = await EditAsync(instance, values, onApproveAsked: () => asked = true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        asked.Should().BeFalse();
        enumeration.Calls.Should().Be(0);
        evaluator.Requests.Should().BeEmpty();
        var pin = edits.Calls.Single().Precondition.AttachmentPins.Should().ContainKey(WorkloadId).WhoseValue;
        pin.Should().BeEquivalentTo(new
        {
            Mode = WorkloadNetworkMode.OperatorNetwork,
            AttachmentNames = new[] { AttachmentName },
        });
        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_while_a_pinned_attachment_is_missing_is_refused_with_the_drift_explanation_whoever_asks(bool approve)
    {
        var instance = SeedAttached();
        network.Existence = _ => WorkloadAttachmentExistence.Read([AttachmentName]);
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, AttachableManifest(), values);
        var asked = false;

        var result = await EditAsync(instance, values, approve: approve, onApproveAsked: () => asked = true);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ValidationFailed);
        result.Error.Should().Contain(AttachmentName).And.Contain("no longer exists");
        asked.Should().BeFalse();
        evaluator.Requests.Should().BeEmpty();
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unreadable_network_is_not_drift_and_an_unrelated_edit_pins_the_consented_names()
    {
        var instance = SeedAttached();
        network.Existence = _ => WorkloadAttachmentExistence.Unreadable("the API server could not be reached");
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        evaluator.Requests.Should().BeEmpty();
        edits.Calls.Single().Precondition.AttachmentPins[WorkloadId].Should().BeEquivalentTo(
            new { AttachmentNames = new[] { AttachmentName } });
    }

    [Fact]
    public async Task An_edit_that_moves_no_network_leaves_a_standing_pin_alone()
    {
        var instance = SeedDevice();
        instance.PinAttachment(PriorPin(), At);
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Fact]
    public async Task A_network_move_on_a_grant_that_holds_no_profile_is_written_and_records_no_profile()
    {
        var manifest = AttachableManifest();
        var instance = SeedRow(manifest, AttachedParameters());
        SeedGrant(consented: null);
        evaluator.Script = _ => Satisfied();
        var values = SwapToProductionLan();
        ScriptEdit(instance, manifest, values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Should().ContainSingle();
        StoredGrant().ConsentedProfile.Should().BeNull();
    }

    [Fact]
    public async Task A_move_onto_two_attachments_pins_both_in_declared_order()
    {
        var instance = SeedAttached();
        evaluator.Script = _ => Satisfied();
        var values = SwapToProductionLan();
        values[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = $"{ProductionLanAttachment},{AttachmentName}";
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Single().Precondition.AttachmentPins[WorkloadId].Should().BeEquivalentTo(new
        {
            Mode = WorkloadNetworkMode.OperatorNetwork,
            AttachmentNames = new[] { ProductionLanAttachment, AttachmentName },
        }, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task A_workload_off_an_operator_network_gets_no_pin()
    {
        var instance = SeedDevice();
        SeedGrant(RequirementsOf(DeviceManifest(), DeviceParameters()));
        var values = Values(("logLevel", "debug"));
        ScriptEdit(instance, DeviceManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Single().Precondition.AttachmentPins.Should().BeEmpty();
    }

    [Fact]
    public async Task The_evaluator_is_asked_about_the_new_attachments_as_the_enumeration_saw_them()
    {
        var instance = SeedAttached(ipv6Required: true);
        evaluator.Script = _ => Satisfied();
        var values = SwapToProductionLan();
        values["zone"] = "attic";
        ScriptEdit(instance, AttachableManifest(ipv6Required: true), values);

        await EditAsync(instance, values);

        var request = evaluator.Requests.Should().ContainSingle().Subject;
        request.Provider.Should().Be(KubernetesProvider.Id);
        request.Mode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
        request.Kind.Should().Be(WorkloadKind.SingleNode);
        request.EnumerationUnavailableReason.Should().BeNull();
        request.NodeEligibilitySelector.Should().Equal(new Dictionary<string, string> { ["zone"] = "attic" });
        request.Attachments.Should().ContainSingle().Which.Should().BeEquivalentTo(new NetworkAttachmentObservation
        {
            Name = ProductionLanAttachment,
            Exists = true,
        });
    }

    [Fact]
    public async Task An_attachment_the_enumeration_does_not_list_is_observed_as_missing()
    {
        var instance = SeedAttached();
        enumeration.Response = enumeration.Response with { Items = [], UnavailableReason = "down (test)" };
        evaluator.Script = _ => Satisfied();
        var values = SwapToProductionLan();
        ScriptEdit(instance, AttachableManifest(), values);

        await EditAsync(instance, values);

        var request = evaluator.Requests.Single();
        request.EnumerationUnavailableReason.Should().Be("down (test)");
        request.NodeEligibilitySelector.Should().BeNull();
        request.Attachments.Single().Should().BeEquivalentTo(new NetworkAttachmentObservation { Name = ProductionLanAttachment, Exists = false });
    }

    [Fact]
    public async Task A_swap_onto_a_network_that_does_not_exist_is_refused_by_its_own_check()
    {
        var instance = SeedAttached();
        evaluator.Script = _ => new NetworkAttachmentEvaluation
        {
            Checks =
            [
                PreflightCheck.Fail(
                    NetworkAttachmentCheckIds.Exists,
                    PreflightSeverity.Error,
                    $"No NetworkAttachmentDefinition named '{ProductionLanAttachment}' is readable in the workloads namespace."),
            ],
        };
        var values = SwapToProductionLan();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ValidationFailed);
        result.Error.Should().Contain("is readable in the workloads namespace");
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_node_error_next_to_a_warning_refuses_on_the_node_error()
    {
        var instance = SeedAttached();
        evaluator.Script = _ => new NetworkAttachmentEvaluation
        {
            Checks =
            [
                PreflightCheck.Fail(NetworkAttachmentCheckIds.Exists, PreflightSeverity.Warning, "advisory finding (test)"),
                PreflightCheck.Fail(NetworkAttachmentCheckIds.NodeEligibility, PreflightSeverity.Error, "no eligible node (test)"),
            ],
        };
        var values = SwapToProductionLan();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ValidationFailed);
        result.Error.Should().Contain("no eligible node (test)").And.NotContain("advisory finding (test)");
        edits.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_satisfied_swap_is_written_with_a_pin_on_the_new_network()
    {
        var instance = SeedAttached();
        evaluator.Script = _ => Satisfied();
        var values = SwapToProductionLan();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Single().Precondition.AttachmentPins[WorkloadId].Should().BeEquivalentTo(new
        {
            Mode = WorkloadNetworkMode.OperatorNetwork,
            AttachmentNames = new[] { ProductionLanAttachment },
        });
        audit.Entries.Should().BeEmpty();
        StoredGrant().ConsentedProfile!.AttachmentNames[WorkloadId].Should().Equal(ProductionLanAttachment);
    }

    [Fact]
    public async Task A_move_to_the_cluster_network_clears_the_pin_and_records_the_narrower_consent()
    {
        var instance = SeedAttached();
        instance.PinAttachment(PriorPin(), At);
        evaluator.Script = _ => throw new InvalidOperationException("nothing to evaluate off an operator network");
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        enumeration.Calls.Should().Be(0);
        edits.Calls.Single().Precondition.AttachmentPins.Should().BeEmpty();
        await lifecycle.Received(1).PinAttachmentAsync(instance.Id, null, Arg.Any<CancellationToken>());
        StoredProfile()!.NetworkMode.Should().Be(WorkloadNetworkMode.Cluster);
    }

    [Fact]
    public async Task A_move_that_leaves_no_pin_behind_does_not_clear_one()
    {
        var instance = SeedAttached();
        var values = ClusterMode();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Fact]
    public async Task An_ipv6_required_workload_swapping_onto_an_existing_network_is_written()
    {
        var instance = SeedAttached(ipv6Required: true);
        evaluator.Script = _ => Satisfied();
        var values = SwapToProductionLan();
        ScriptEdit(instance, AttachableManifest(ipv6Required: true), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_provider_Reeve_cannot_interrogate_lets_the_swap_through_on_the_names()
    {
        var instance = SeedAttached();
        provider = ManualProvider.Descriptor;
        enumeration.Response = new WorkloadNetworkAttachmentListResponse
        {
            Provider = ManualProvider.Id,
            Items = [],
            UnavailableReason = WorkloadNetworkAttachmentUnavailableReasons.NotSupported,
        };
        evaluator.Script = _ => new NetworkAttachmentEvaluation
        {
            Checks = [PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "Reeve cannot verify an out-of-band network.")],
        };
        var values = SwapToProductionLan();
        ScriptEdit(instance, AttachableManifest(), values);

        var result = await EditAsync(instance, values);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        edits.Calls.Single().Precondition.AttachmentPins[WorkloadId].Should().BeEquivalentTo(new
        {
            Mode = WorkloadNetworkMode.OperatorNetwork,
            AttachmentNames = new[] { ProductionLanAttachment },
        });
    }

    [Fact]
    public void Paths_are_equal_only_when_every_kind_is_the_same_set()
    {
        var baseline = new WorkloadPrivilegeRequirements
        {
            Kind = WorkloadKind.SingleNode,
            DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/a", "/dev/b" },
            DbusPaths = new HashSet<string>(StringComparer.Ordinal) { "/run/dbus" },
            HostPaths = new HashSet<string>(StringComparer.Ordinal) { "/srv" },
        };

        WorkloadParameterEditGate.PathsEqual(baseline, baseline with
        {
            DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/b", "/dev/a" },
            Privileged = true,
        }).Should().BeTrue("order and non-path facts are not paths");
        WorkloadParameterEditGate.PathsEqual(baseline, baseline with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/a" } }).Should().BeFalse();
        WorkloadParameterEditGate.PathsEqual(baseline, baseline with { DbusPaths = new HashSet<string>(StringComparer.Ordinal) }).Should().BeFalse();
        WorkloadParameterEditGate.PathsEqual(baseline, baseline with { HostPaths = new HashSet<string>(StringComparer.Ordinal) { "/srv", "/mnt" } }).Should().BeFalse();
    }

    [Fact]
    public void A_mask_over_a_blank_stored_value_drops_the_key_instead_of_keeping_the_blank()
    {
        var merged = WorkloadParameterEditGate.NetworkPostureChange.Merge(
            Values(("token", ""), ("logLevel", "info")), Values(("token", "***")));

        merged.Should().Equal(Values(("logLevel", "info")));
    }

    [Fact]
    public void The_posture_names_the_mode_and_attachments_on_each_side()
    {
        var change = WorkloadParameterEditGate.NetworkPostureChange.Between(
            AttachableManifest(), AttachedParameters(), ClusterMode(), KubernetesProvider.Descriptor);

        change.OldMode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
        change.NewMode.Should().Be(WorkloadNetworkMode.Cluster);
        change.OldAttachments.Should().Equal(AttachmentName);
        change.IsChange.Should().BeTrue();
        WorkloadParameterEditGate.NetworkPostureChange.Between(
                AttachableManifest(), AttachedParameters(), Values(("logLevel", "debug")), KubernetesProvider.Descriptor)
            .IsChange.Should().BeFalse();
    }

    [Fact]
    public void A_masked_value_keeps_what_is_stored_and_a_mask_over_nothing_is_dropped()
    {
        var stored = Values(("apiPassword", "s3cret"), ("logLevel", "info"));

        var merged = WorkloadParameterEditGate.NetworkPostureChange.Merge(
            stored,
            Values(("apiPassword", "***"), ("token", "***"), ("logLevel", "debug")));

        merged.Should().Equal(Values(("apiPassword", "s3cret"), ("logLevel", "debug")));
    }

    private static Dictionary<string, string?> Values(params (string Key, string? Value)[] entries)
        => entries.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

    private static WorkloadManifest DeviceManifest() => new()
    {
        Id = WorkloadId,
        DisplayName = "Z-Wave controller",
        Image = new WorkloadImage { Ref = "ghcr.io/reeve-iot/zwave", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.SingleNode,
        Privileges = new WorkloadPrivileges { Devices = [new WorkloadDevice { Parameter = "serialPort" }] },
        Parameters =
        [
            new WorkloadParameter { Name = "serialPort", Type = WorkloadParameterType.DevicePath, Required = true },
            new WorkloadParameter { Name = "logLevel", Type = WorkloadParameterType.Text, Default = "info" },
            new WorkloadParameter { Name = "apiPassword", Type = WorkloadParameterType.Password },
        ],
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };

    private static Dictionary<string, string?> DeviceParameters()
        => Values(("serialPort", "/dev/ttyUSB0"), ("logLevel", "info"));

    private static WorkloadManifest AttachableManifest(bool ipv6Required = false) => DeviceManifest() with
    {
        Network = new WorkloadNetwork
        {
            Ipv6Required = ipv6Required,
            Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "net.iot", Description = "The operator's IoT segment." }],
        },
        Parameters =
        [
            new WorkloadParameter { Name = "serialPort", Type = WorkloadParameterType.DevicePath, Required = true },
            new WorkloadParameter { Name = "net.iot", Type = WorkloadParameterType.NetworkAttachment },
            new WorkloadParameter { Name = "zone", Type = WorkloadParameterType.NodeSelector },
            new WorkloadParameter { Name = "logLevel", Type = WorkloadParameterType.Text, Default = "info" },
        ],
    };

    private static Dictionary<string, string?> AttachedParameters() => Values(
        ("serialPort", "/dev/ttyUSB0"),
        ("logLevel", "info"),
        (WorkloadNetworkAttachmentGrammar.NetworkModeParameter, WorkloadNetworkAttachmentGrammar.OperatorNetworkMode),
        (WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter, AttachmentName));

    private static Dictionary<string, string?> SwapToProductionLan() => Values(
        (WorkloadNetworkAttachmentGrammar.NetworkModeParameter, WorkloadNetworkAttachmentGrammar.OperatorNetworkMode),
        (WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter, ProductionLanAttachment));

    private static Dictionary<string, string?> ClusterMode()
        => Values((WorkloadNetworkAttachmentGrammar.NetworkModeParameter, WorkloadNetworkAttachmentGrammar.ClusterMode));

    private WorkloadInstance SeedDevice() => SeedRow(DeviceManifest(), DeviceParameters());

    private WorkloadInstance SeedAttached(bool ipv6Required = false)
    {
        var manifest = AttachableManifest(ipv6Required);
        var instance = SeedRow(manifest, AttachedParameters());
        SeedGrant(RequirementsOf(manifest, AttachedParameters()), names: [AttachmentName]);
        return instance;
    }

    private static WorkloadInstance CopyOf(WorkloadInstance source, Action<WorkloadInstance>? change = null)
    {
        var copy = WorkloadInstance.Create(source.Id, source.GroupInstanceId, source.GroupId, source.WorkloadId, At);
        copy.SetProvider(KubernetesProvider.Id, At);
        copy.SetResolvedParameters(new Dictionary<string, string?>(source.GetResolvedParameters()), At);
        copy.PinAttachment(source.ReadAttachmentPin().Value, At);
        change?.Invoke(copy);
        return copy;
    }

    private WorkloadInstance SeedRow(
        WorkloadManifest manifest, IReadOnlyDictionary<string, string?> parameters, string groupId = ModuleId)
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), groupId, WorkloadId, At);
        instance.SetProvider(KubernetesProvider.Id, At);
        instance.SetResolvedParameters(parameters, At);
        rows.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(_ => WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest,
            ResolvedParameters = parameters,
            Settings = new WorkloadOrchestratorSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = instance.GroupInstanceId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = provider,
            Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        return instance;
    }

    private WorkloadInstance SeedApplicationRow(WorkloadPrivilegeRequirements consented)
    {
        var instance = SeedRow(DeviceManifest(), DeviceParameters(), groupId: "matter-bridge");
        db.WorkloadApplications.Add(new Reeve.Domain.Applications.WorkloadApplication(
            instance.GroupInstanceId,
            "matter-bridge",
            "Matter bridge",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
            {
                [WorkloadId] = consented,
            }),
            deployedByUserId: null,
            At.AddDays(-1)));
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return instance;
    }

    private void SeedSibling(WorkloadPrivilegeRequirements current)
    {
        var siblingId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(siblingId, ModuleId, "Second stick", isEnabled: true, At));
        db.SaveChanges();
        db.ChangeTracker.Clear();
        var row = WorkloadInstance.Create(Guid.NewGuid(), siblingId, ModuleId, WorkloadId, At);
        rows.ListByPluginInstanceAsync(siblingId, Arg.Any<CancellationToken>()).Returns([row]);
        ScriptEdit(row, current, current);
    }

    private void ConfigureSecretProvider()
    {
        var secretProvider = Substitute.For<Reeve.Application.Secrets.ISecretProvider>();
        secretProvider.Id.Returns("vault");
        secretProvider.AllowedPrefixes.Returns(["apps/device"]);
        secretProviders.Providers.Returns((IReadOnlyCollection<Reeve.Application.Secrets.ISecretProvider>)[secretProvider]);
        secretProviders.TryGet("vault", out Arg.Any<Reeve.Application.Secrets.ISecretProvider>())
            .Returns(call =>
            {
                call[1] = secretProvider;
                return true;
            });
    }

    private void SeedGrant(
        WorkloadPrivilegeRequirements? consented,
        bool permitsDeployment = true,
        (string WorkloadId, WorkloadPrivilegeRequirements Requirements)? others = null,
        IReadOnlyList<string>? names = null)
    {
        var workloads = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal);
        if (consented is not null)
        {
            workloads[WorkloadId] = consented;
        }

        if (others is { } other)
        {
            workloads[other.WorkloadId] = other.Requirements;
        }

        var grant = new PluginGrant(
            SourceId, ModuleId, permitsDeployment ? [PluginPermissions.WorkloadsDeploy] : [], [], [], At.AddDays(-1), installedVersion: "1.0.0");
        if (workloads.Count > 0)
        {
            grant.SetConsentedProfile(new ConsentedDeploymentProfile(workloads)
            {
                AttachmentNames = names is null
                    ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                    : new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [WorkloadId] = names },
            }, At.AddDays(-1));
        }

        db.PluginGrants.Add(grant);
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private void ScriptEdit(WorkloadInstance instance, WorkloadManifest manifest, IReadOnlyDictionary<string, string?> values)
    {
        var stored = instance.GetResolvedParameters();
        var merged = WorkloadParameterEditGate.NetworkPostureChange.Merge(stored, values);
        ScriptEdit(instance, RequirementsOf(manifest, stored), RequirementsOf(manifest, merged));
    }

    private void ScriptEdit(WorkloadInstance instance, WorkloadPrivilegeRequirements? before, WorkloadPrivilegeRequirements after)
        => requirements.ForParameterEditAsync(instance.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                Before = before is null
                    ? null
                    : new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { [WorkloadId] = before },
                After = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { [WorkloadId] = after },
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = Fingerprint,
            }));

    private WorkloadPrivilegeRequirements RequirementsOf(WorkloadManifest manifest, IReadOnlyDictionary<string, string?> stored)
    {
        var resolved = WorkloadParameterResolver.Resolve(manifest, stored, provider);
        return WorkloadPrivilegeRequirements.FromWorkload(
            manifest,
            resolved.Where(e => e.Value is not null).ToDictionary(e => e.Key, e => e.Value!, StringComparer.Ordinal));
    }

    private PluginGrant StoredGrant() => db.PluginGrants.AsNoTracking().Single();

    private WorkloadPrivilegeRequirements? StoredProfile() => StoredGrant().ConsentedProfile?.Workloads.GetValueOrDefault(WorkloadId);

    private static WorkloadAttachmentPin PriorPin() => new()
    {
        Mode = WorkloadNetworkMode.OperatorNetwork,
        AttachmentNames = [AttachmentName],
    };

    private static NetworkAttachmentEvaluation Satisfied() => new()
    {
        Checks = [PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "present")],
    };

    private sealed record EditCall(
        Guid InstanceId, IReadOnlyDictionary<string, string?> Values, Guid? Actor, WorkloadWritePrecondition Precondition);

    private sealed class RecordingEditService : IWorkloadParameterEditService
    {
        public WorkloadParameterEditResult Result { get; set; } = WorkloadParameterEditResult.Success();

        public List<EditCall> Calls { get; } = [];

        public int LostRaces { get; set; }

        public Guid? ConflictEntityId { get; set; }

        public Task<WorkloadParameterEditResult> RebindPasswordReferenceAsync(
            Guid workloadInstanceId, string parameterName, string expectedStoredLiteral, string reference,
            Guid? actorUserId, bool isVersionPinned, CancellationToken cancellationToken = default)
            => Task.FromResult(Result);

        public Task<WorkloadParameterEditResult> UpdateParametersAsync(
            Guid workloadInstanceId,
            IReadOnlyDictionary<string, string?> newValues,
            Guid? actorUserId,
            WorkloadWritePrecondition precondition,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(new(workloadInstanceId, newValues, actorUserId, precondition));
            if (Calls.Count <= LostRaces)
            {
                throw new WorkloadConcurrencyConflictException("written by someone else (test)") { EntityId = ConflictEntityId ?? workloadInstanceId };
            }

            return Task.FromResult(Result);
        }
    }

    private sealed class ScriptedEvaluator : INetworkAttachmentEvaluator
    {
        public Func<NetworkAttachmentEvaluationRequest, NetworkAttachmentEvaluation>? Script { get; set; }

        public List<NetworkAttachmentEvaluationRequest> Requests { get; } = [];

        public Task<NetworkAttachmentEvaluation> EvaluateAsync(
            NetworkAttachmentEvaluationRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Script?.Invoke(request) ?? NetworkAttachmentEvaluation.NotEvaluated);
        }
    }

    private sealed class ScriptedEnumeration : INetworkAttachmentEnumerationService
    {
        public int Calls { get; private set; }

        public WorkloadNetworkAttachmentListResponse Response { get; set; } = new()
        {
            Provider = KubernetesProvider.Id,
            Items =
            [
                new WorkloadNetworkAttachmentDto { Name = AttachmentName },
                new WorkloadNetworkAttachmentDto { Name = ProductionLanAttachment },
            ],
        };

        public Task<WorkloadNetworkAttachmentListResponse> ListAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Response);
        }
    }

    private sealed class RecordingAudit : IAuditWriter
    {
        public List<AuditEntry> Entries { get; } = [];

        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class FaultingConsentStore(IDeploymentConsentStore inner, Exception fault) : IDeploymentConsentStore
    {
        public Task<ConsentedDeploymentProfile?> GetProfileAsync(Guid sourceId, string moduleId, CancellationToken cancellationToken)
            => inner.GetProfileAsync(sourceId, moduleId, cancellationToken);

        public Task<bool> SetProfileAsync(
            Guid sourceId, string moduleId, ConsentedDeploymentProfile? profile, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
            => Task.FromException<bool>(fault);

        public Task<bool> WidenProfileAsync(
            Guid sourceId, string moduleId, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required,
            DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
            => inner.WidenProfileAsync(sourceId, moduleId, required, updatedAtUtc, cancellationToken);

        public Task<bool> RecordAttachmentNamesAsync(
            Guid sourceId, string moduleId, IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames,
            DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
            => inner.RecordAttachmentNamesAsync(sourceId, moduleId, attachmentNames, updatedAtUtc, cancellationToken);

        public Task RemoveAsync(string moduleId, CancellationToken cancellationToken) => inner.RemoveAsync(moduleId, cancellationToken);

        public Task<PluginGrant?> GetEffectiveGrantAsync(string moduleId, CancellationToken cancellationToken)
            => inner.GetEffectiveGrantAsync(moduleId, cancellationToken);
    }
}
