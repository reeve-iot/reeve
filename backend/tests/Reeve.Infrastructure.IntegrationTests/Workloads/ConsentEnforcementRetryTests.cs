using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class ConsentEnforcementRetryTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_swallowed_uninstall_race_converges_and_does_not_poison_the_next_module()
    {
        var name = $"{nameof(A_swallowed_uninstall_race_converges_and_does_not_poison_the_next_module)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(name);
        var revokedId = Guid.NewGuid();
        var activeId = Guid.NewGuid();
        var revoked = new PluginInstance(revokedId, "acme.aaa-privileged", "Privileged", true, At);
        var active = new PluginInstance(activeId, "acme.zzz-active", "Active", true, At);
        db.PluginInstances.AddRange(revoked, active);
        db.PluginGrants.Add(Revoked("acme.aaa-privileged"));
        db.PluginGrants.Add(Grant("acme.zzz-active", Service()));
        var revokedRow = Deployed(revokedId, "acme.aaa-privileged");
        var activeRow = Deployed(activeId, "acme.zzz-active", suspended: true);
        db.Workloads().WorkloadInstances.AddRange(revokedRow, activeRow);
        await db.SaveAllAsync();

        await using var peer = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var rows = HostModuleStore.InstanceRepository(db);
        var lifecycle = new DatabaseLifecycle(rows);
        var raced = false;
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var row = call.Arg<WorkloadInstance>();
                if (row.Id == revokedRow.Id && !raced)
                {
                    raced = true;
                    var concurrent = await peer.Workloads().WorkloadInstances.SingleAsync(item => item.Id == row.Id);
                    concurrent.SetAppliedSpecHash("concurrent", At.AddSeconds(1));
                    await peer.Workloads().SaveChangesAsync();
                }

                return InputsFor(row.WorkloadId, row.Id == revokedRow.Id);
            });
        var requirements = Substitute.For<IWorkloadRequirementsService>();
        requirements.ForParameterEditAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Found(call.Arg<Guid>() == revokedRow.Id ? Privileged() : Service())));
        var enforcer = CreateEnforcer(db, rows, lifecycle, inputs, requirements);

        await enforcer.EnforceAllAsync(CancellationToken.None);

        var final = await db.Workloads().WorkloadInstances.AsNoTracking().Where(row => row.Id == revokedRow.Id || row.Id == activeRow.Id).ToListAsync();
        final.Single(row => row.Id == revokedRow.Id).State.Should().Be(WorkloadInstanceState.Terminating);
        final.Single(row => row.Id == activeRow.Id).State.Should().Be(WorkloadInstanceState.Deploying);
        lifecycle.UninstallCalls.Should().BeGreaterThan(1);
        lifecycle.ResumeCalls.Should().Contain(activeId);
    }

    [Fact]
    public async Task Resume_retries_from_a_new_grant_and_tears_down_when_privileged_consent_was_revoked()
    {
        var name = $"{nameof(Resume_retries_from_a_new_grant_and_tears_down_when_privileged_consent_was_revoked)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(name);
        var ownerId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(ownerId, "acme.resume", "Resume", true, At));
        var grant = Grant("acme.resume", Privileged());
        db.PluginGrants.Add(grant);
        var row = Deployed(ownerId, "acme.resume", suspended: true);
        db.Workloads().WorkloadInstances.Add(row);
        await db.SaveAllAsync();

        await using var peer = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var rows = HostModuleStore.InstanceRepository(db);
        var lifecycle = new DatabaseLifecycle(rows)
        {
            BeforeFirstResumeWrite = async () =>
            {
                var concurrent = await peer.Workloads().WorkloadInstances.SingleAsync(item => item.Id == row.Id);
                concurrent.SetAppliedSpecHash("operator-write", At.AddSeconds(1));
                await peer.Workloads().SaveChangesAsync();
                var peerGrant = await peer.PluginGrants.SingleAsync(item => item.Id == grant.Id);
                peerGrant.SetConsentedProfile(new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>()), At.AddSeconds(1));
                await peer.SaveChangesAsync();
            },
        };
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(InputsFor(call.Arg<WorkloadInstance>().WorkloadId, privileged: true)));
        var requirements = Substitute.For<IWorkloadRequirementsService>();
        requirements.ForParameterEditAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Found(Privileged())));
        var enforcer = CreateEnforcer(db, rows, lifecycle, inputs, requirements);

        await enforcer.EnforceModuleAsync("acme.resume", CancellationToken.None);

        (await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(item => item.Id == row.Id))
            .State.Should().Be(WorkloadInstanceState.Terminating);
        lifecycle.ResumeCalls.Should().ContainSingle().Which.Should().Be(ownerId);
        lifecycle.UninstallCalls.Should().Be(1);
    }

    private static WorkloadConsentEnforcer CreateEnforcer(
        ReeveDbContext db,
        IWorkloadInstanceRepository rows,
        IWorkloadLifecycleService lifecycle,
        IWorkloadReconcileInputsProvider inputs,
        IWorkloadRequirementsService requirements)
    {
        var intents = Substitute.For<IActiveWorkloadIntentProvider>();
        intents.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Guid?>(null));
        return new WorkloadConsentEnforcer(db, HostModuleStore.ConsentStore(db), requirements, lifecycle, rows, inputs,
            intents, Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), NoPins(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadDiagnosticsSinkFactory>(), Substitute.For<Reeve.Application.Alerts.IOpenAlertReader>(),
            NullLogger<WorkloadConsentEnforcer>.Instance);
    }

    private static IAttachmentPinBuilder NoPins()
    {
        var pins = Substitute.For<IAttachmentPinBuilder>();
        pins.PinsAsync(Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, Reeve.Workloads.Abstractions.Domain.Network.WorkloadAttachmentPin>(StringComparer.Ordinal));
        return pins;
    }

    private static PluginGrant Grant(string moduleId, WorkloadPrivilegeRequirements consent)
    {
        var grant = new PluginGrant(Guid.NewGuid(), moduleId, [PluginPermissions.WorkloadsDeploy], [], [], At, installedVersion: "1.0.0");
        grant.SetConsentedProfile(new ConsentedDeploymentProfile(
            new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { ["camera"] = consent }), At);
        return grant;
    }

    private static PluginGrant Revoked(string moduleId)
    {
        var grant = new PluginGrant(Guid.NewGuid(), moduleId, [PluginPermissions.WorkloadsDeploy], [], [], At, installedVersion: "1.0.0");
        grant.SetConsentedProfile(new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>()), At);
        return grant;
    }

    private static WorkloadInstance Deployed(Guid ownerId, string moduleId, bool suspended = false)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), ownerId, moduleId, "camera", At);
        row.SetProvider(KubernetesProvider.Id, At);
        row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, At);
        row.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.HealthLost, null, At);
        if (suspended)
        {
            row.TransitionTo(WorkloadInstanceState.Suspended, WorkloadStateReason.SuspendedByHost, null, At);
        }

        return row;
    }

    private static WorkloadPrivilegeRequirements Service() => new() { Kind = WorkloadKind.Service };

    private static WorkloadPrivilegeRequirements Privileged() => new() { Kind = WorkloadKind.Service, RunAsRoot = true };

    private static WorkloadRequirementsResult Found(WorkloadPrivilegeRequirements desired)
        => WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
        {
            After = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { ["camera"] = desired },
            Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
            AddedWorkloadIds = [],
            RemovedWorkloadIds = [],
            Fingerprint = "integration",
        });

    private static WorkloadReconcileInputsResult InputsFor(string workloadId, bool privileged)
        => WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = new WorkloadManifest
            {
                Id = workloadId,
                DisplayName = workloadId,
                Image = new WorkloadImage { Ref = "registry/image", Digest = "sha256:" + new string('a', 64) },
                Kind = WorkloadKind.Service,
                Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
                Privileges = privileged ? new WorkloadPrivileges { Privileged = true } : null,
            },
            ResolvedParameters = new Dictionary<string, string?>(),
            Settings = new WorkloadOrchestratorSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = Guid.NewGuid(), SecretName = "reeve-workload" },
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
        });

    private sealed class DatabaseLifecycle(IWorkloadInstanceRepository rows) : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public int UninstallCalls { get; private set; }
        public List<Guid> ResumeCalls { get; } = [];
        public Func<Task>? BeforeFirstResumeWrite { get; init; }
        private bool resumeRaceFired;

        public async Task BeginUninstallAsync(Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default)
        {
            UninstallCalls++;
            foreach (var row in await rows.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken))
            {
                row.SetRetention(retention, At);
                row.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, At);
                try
                {
                    await rows.UpdateAsync(row, cancellationToken);
                }
                catch (WorkloadConcurrencyConflictException)
                {
                }
            }
        }

        public async Task ResumeAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
        {
            ResumeCalls.Add(moduleInstanceId);
            if (!resumeRaceFired && BeforeFirstResumeWrite is not null)
            {
                resumeRaceFired = true;
                await BeforeFirstResumeWrite();
            }

            foreach (var row in await rows.ListByPluginInstanceAsync(moduleInstanceId, cancellationToken))
            {
                row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.ResumedByHost, null, At);
                await rows.UpdateAsync(row, cancellationToken);
            }
        }

        public Task SuspendAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<WorkloadMaterializeResult> MaterializeAsync(WorkloadGroupInstall install, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WorkloadGroupAdoptOutcome> AdoptGroupAsync(string moduleId, string sourceKey, string? installedVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> PinAttachmentAsync(Guid workloadInstanceId, Reeve.Workloads.Abstractions.Domain.Network.WorkloadAttachmentPin? pin, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetParametersAsync(Guid workloadInstanceId, IReadOnlyDictionary<string, string?> resolvedParameters, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CompleteTeardownAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
