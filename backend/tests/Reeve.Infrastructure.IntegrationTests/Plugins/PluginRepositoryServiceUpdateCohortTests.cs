using System.Formats.Tar;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Update;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginRepositoryServiceUpdateCohortTests
{
    private const string PluginTypeId = "cohort-agent";
    private const string CandidateVersion = "2.0.0";
    private const string DllAssetName = "CohortAgent.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private static readonly DateTimeOffset At = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repositoryId = Guid.NewGuid();
    private readonly Guid clickedInstanceId = Guid.NewGuid();
    private readonly Guid siblingInstanceId = Guid.NewGuid();
    private readonly Guid instanceWithoutWorkloadsId = Guid.NewGuid();
    private readonly Guid clickedIntentId = Guid.NewGuid();
    private readonly string pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-cohort-" + Guid.NewGuid().ToString("N"));

    private static readonly string ManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{CandidateVersion}}",
      "displayName": "Cohort Agent",
      "dllAssetName": "{{DllAssetName}}",
      "sha256": "{{PluginFixtureEntry.Sha256}}",
      "permissions": ["workloads.deploy"],
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "agent",
            "displayName": "Agent",
            "image": { "ref": "registry.example.com/cohort/agent", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "service",
            "parameters": [ { "name": "port", "type": "text" } ],
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    private static readonly string OperatorNetworkManifestJson = ManifestJson
        .Replace("\"kind\": \"service\",", "\"kind\": \"single-node\",", StringComparison.Ordinal)
        .Replace(
            "\"parameters\": [ { \"name\": \"port\", \"type\": \"text\" } ],",
            "\"network\": { \"attachments\": [ { \"parameter\": \"net.iot\" } ] }, "
                + "\"parameters\": [ { \"name\": \"net.iot\", \"type\": \"networkAttachment\" } ],",
            StringComparison.Ordinal);

    private static Dictionary<string, string?> OnNetworks(string attachments) => new(StringComparer.Ordinal)
    {
        [Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
            Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        [Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = attachments,
    };

    [Fact]
    public async Task An_update_staged_from_the_fallback_instance_records_its_networks_not_the_requested_ones()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_staged_from_the_fallback_instance_records_its_networks_not_the_requested_ones));
        Seed(db, OperatorNetworkManifestJson);
        var deployed = WorkloadInstance.Create(Guid.NewGuid(), siblingInstanceId, PluginTypeId, "agent", At);
        deployed.SetResolvedParameters(OnNetworks("lan-a"), At);
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.ListByPluginInstanceAsync(siblingInstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([deployed]));
        foreach (var id in new[] { clickedInstanceId, instanceWithoutWorkloadsId })
        {
            rows.ListByPluginInstanceAsync(id, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        }
        var requirements = Substitute.For<IWorkloadRequirementsService>();
        requirements.ForUpdateAsync(siblingInstanceId, CandidateVersion,
                Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(RequirementsFound(networkMode: WorkloadNetworkMode.OperatorNetwork)));
        var initiator = Substitute.For<IWorkloadUpdateInitiator>();
        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateInitiationResult { Outcome = WorkloadUpdateInitiationOutcome.Started, IntentId = clickedIntentId });
        var consent = Substitute.For<IDeploymentConsentStore>();
        consent.WidenProfileAsync(repositoryId, PluginTypeId, Arg.Any<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var evaluator = Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluation.NotEvaluated);
        var enumeration = Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>();
        enumeration.ListAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadNetworkAttachmentListResponse
        {
            Provider = Reeve.Workloads.Providers.Kubernetes.KubernetesProvider.Id,
        });
        var puller = Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
        puller.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));
        Directory.CreateDirectory(pluginsRoot);

        var response = await Service(db, initiator, consent, rows: rows, requirements: requirements, ociClient: puller,
            attachmentEvaluator: evaluator, attachmentEnumeration: enumeration, approver: true).InstallAsync(
            actorId, repositoryId,
            new InstallPluginFromRepositoryRequest(CandidateVersion, "Cohort Agent", WorkloadConsentAcknowledged: true,
                AcknowledgedAnomalies: ["unsigned_install"], DeploymentParameters: OnNetworks("lan-b"),
                InstanceId: clickedInstanceId),
            CancellationToken.None);

        response.WorkloadUpdateIntentId.Should().Be(clickedIntentId);
        await consent.Received(1).RecordAttachmentNamesAsync(repositoryId, PluginTypeId,
            Arg.Is<IReadOnlyDictionary<string, IReadOnlyList<string>>>(names =>
                names.Count == 1 && names["agent"].SequenceEqual(new[] { "lan-a" })),
            Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Two_workload_instances_start_one_ordered_cohort_and_record_consent_once()
    {
        await using var db = TestDbContextFactory.Create(nameof(Two_workload_instances_start_one_ordered_cohort_and_record_consent_once));
        Seed(db);
        var initiator = Substitute.For<IWorkloadUpdateInitiator, IWorkloadUpdateCohortInitiator>();
        var consent = Substitute.For<IDeploymentConsentStore>();
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        foreach (var id in new[] { clickedInstanceId, siblingInstanceId })
        {
            rows.ListByPluginInstanceAsync(id, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                    [WorkloadInstance.Create(Guid.NewGuid(), id, "cohort-agent", "agent", At)]));
        }
        rows.ListByPluginInstanceAsync(instanceWithoutWorkloadsId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));

        var requirements = Substitute.For<IWorkloadRequirementsService>();
        requirements.ForUpdateAsync(Arg.Any<Guid>(), CandidateVersion,
                Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(RequirementsFound(
                privileged: call.Arg<Guid>() == siblingInstanceId)));
        var submitted = new Dictionary<string, string?> { ["port"] = "5541" };
        var puller = Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
        puller.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));
        Directory.CreateDirectory(pluginsRoot);
        ((IWorkloadUpdateCohortInitiator)initiator).InitiateCohortAsync(
                Arg.Any<WorkloadUpdateCohortInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateCohortInitiationResult
            {
                Outcome = WorkloadUpdateInitiationOutcome.Started,
                Members =
                [
                    new WorkloadUpdateCohortMemberIntent(clickedInstanceId, clickedIntentId, 0),
                    new WorkloadUpdateCohortMemberIntent(siblingInstanceId, Guid.NewGuid(), 1),
                ],
            });
        consent.WidenProfileAsync(repositoryId, PluginTypeId, Arg.Any<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var response = await Service(db, initiator, consent, rows: rows, requirements: requirements,
            ociClient: puller).InstallAsync(actorId, repositoryId,
            new InstallPluginFromRepositoryRequest(CandidateVersion, "Cohort Agent",
                AcknowledgedAnomalies: ["unsigned_install"], DeploymentParameters: submitted, InstanceId: clickedInstanceId),
            CancellationToken.None);

        response.WorkloadUpdateIntentId.Should().Be(clickedIntentId);
        await ((IWorkloadUpdateCohortInitiator)initiator).Received(1).InitiateCohortAsync(
            Arg.Is<WorkloadUpdateCohortInitiationRequest>(request =>
                request.Members.Count == 2
                && request.Members[0].GroupInstanceId == clickedInstanceId
                && request.Members[0].OperatorParameters!["port"] == "5541"
                && request.Members[1].GroupInstanceId == siblingInstanceId
                && request.Members[1].OperatorParameters == null),
            Arg.Any<CancellationToken>());
        await requirements.Received(1).ForUpdateAsync(clickedInstanceId, CandidateVersion,
            Arg.Is<IReadOnlyDictionary<string, string?>?>(values => values != null && values["port"] == "5541"),
            Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>());
        await requirements.Received(1).ForUpdateAsync(siblingInstanceId, CandidateVersion, null, null,
            Arg.Any<CancellationToken>());
        await requirements.DidNotReceive().ForUpdateAsync(instanceWithoutWorkloadsId, CandidateVersion,
            Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<IReadOnlyCollection<string>?>(),
            Arg.Any<CancellationToken>());
        await consent.Received(1).WidenProfileAsync(repositoryId, PluginTypeId,
            Arg.Is<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>>(profile =>
                profile.Count == 1 && profile.ContainsKey("agent") && profile["agent"].Privileged),
            Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_build_split_refuses_before_the_cohort_or_consent_is_started()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_build_split_refuses_before_the_cohort_or_consent_is_started));
        Seed(db);
        var initiator = Substitute.For<IWorkloadUpdateInitiator, IWorkloadUpdateCohortInitiator>();
        var consent = Substitute.For<IDeploymentConsentStore>();
        var hostBuilds = Substitute.For<IHostBuildConsensus>();
        var calls = 0;
        hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<HostBuildSplit?>(calls++ == 0
                ? null
                : new HostBuildSplit("Replicas run different builds.")));
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        foreach (var id in new[] { clickedInstanceId, siblingInstanceId })
        {
            rows.ListByPluginInstanceAsync(id, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                    [WorkloadInstance.Create(Guid.NewGuid(), id, "cohort-agent", "agent", At)]));
        }
        rows.ListByPluginInstanceAsync(instanceWithoutWorkloadsId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        var requirements = Substitute.For<IWorkloadRequirementsService>();
        requirements.ForUpdateAsync(Arg.Any<Guid>(), CandidateVersion,
                Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(RequirementsFound()));
        var puller = Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
        puller.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));
        Directory.CreateDirectory(pluginsRoot);

        var act = () => Service(db, initiator, consent, hostBuilds, rows, requirements, puller).InstallAsync(
            actorId, repositoryId,
            new InstallPluginFromRepositoryRequest(CandidateVersion, "Cohort Agent",
                AcknowledgedAnomalies: ["unsigned_install"], InstanceId: clickedInstanceId), CancellationToken.None);

        var refusal = await act.Should().ThrowAsync<PluginInstallFailedException>();
        refusal.Which.Reason.Should().Be(PluginInstallFailedException.HostBuildsMixedReason);
        await ((IWorkloadUpdateCohortInitiator)initiator).DidNotReceiveWithAnyArgs()
            .InitiateCohortAsync(default!, default);
        await consent.DidNotReceiveWithAnyArgs().WidenProfileAsync(default, default!, default!, default, default);
        await hostBuilds.Received(2).FindSplitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_changed_workload_instance_set_refuses_before_cohort_and_consent()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_changed_workload_instance_set_refuses_before_cohort_and_consent));
        Seed(db);
        var initiator = Substitute.For<IWorkloadUpdateInitiator, IWorkloadUpdateCohortInitiator>();
        var consent = Substitute.For<IDeploymentConsentStore>();
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        foreach (var id in new[] { clickedInstanceId, siblingInstanceId, instanceWithoutWorkloadsId })
        {
            rows.ListByPluginInstanceAsync(id, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                    [WorkloadInstance.Create(Guid.NewGuid(), id, "cohort-agent", "agent", At)]));
        }

        var members = new[]
        {
            (new PluginInstance(clickedInstanceId, PluginTypeId, "Cohort Agent", true, At),
                new PluginRepositoryService.JudgedWorkloadUpdate(
                    new WorkloadWritePrecondition { RequirementsFingerprint = "clicked", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                    new Dictionary<string, WorkloadPrivilegeRequirements>()),
                (IReadOnlyDictionary<string, string?>?)new Dictionary<string, string?> { ["port"] = "5541" },
                (IReadOnlyList<string>?)null),
            (new PluginInstance(siblingInstanceId, PluginTypeId, "Cohort Agent", true, At),
                new PluginRepositoryService.JudgedWorkloadUpdate(
                    new WorkloadWritePrecondition { RequirementsFingerprint = "sibling", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                    new Dictionary<string, WorkloadPrivilegeRequirements>()),
                (IReadOnlyDictionary<string, string?>?)null,
                (IReadOnlyList<string>?)null),
        };

        var act = () => Service(db, initiator, consent, rows: rows).InitiateWorkloadUpdateCohortAsync(
            actorId, Repository(), Release(), repositoryId, PluginTypeId, CandidateVersion, clickedInstanceId,
            members, new Dictionary<string, string?> { ["port"] = "5541" }, null,
            new PluginGrant(repositoryId, PluginTypeId, [DeploymentGrantPrecedence.DeployCode], [], [], At),
            new Dictionary<string, WorkloadPrivilegeRequirements>(), new Dictionary<string, IReadOnlyList<string>>(),
            isAutoUpdate: false, CancellationToken.None);

        var refusal = await act.Should().ThrowAsync<PluginInstallFailedException>();
        refusal.Which.Reason.Should().Be(PluginRepositoryService.InstallInProgressReason);
        refusal.Which.Message.Should().Contain("retry");
        await ((IWorkloadUpdateCohortInitiator)initiator).DidNotReceiveWithAnyArgs()
            .InitiateCohortAsync(default!, default);
        await consent.DidNotReceiveWithAnyArgs().WidenProfileAsync(default, default!, default!, default, default);
    }

    [Fact]
    public async Task A_single_instance_changed_member_set_refuses_before_initiation()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_single_instance_changed_member_set_refuses_before_initiation));
        Seed(db);
        var initiator = Substitute.For<IWorkloadUpdateInitiator>();
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.ListByPluginInstanceAsync(clickedInstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [WorkloadInstance.Create(Guid.NewGuid(), clickedInstanceId, PluginTypeId, "agent", At)]));
        rows.ListByPluginInstanceAsync(siblingInstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        rows.ListByPluginInstanceAsync(instanceWithoutWorkloadsId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));

        var locks = Substitute.For<IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (call.ArgAt<string>(0) == PluginRepositoryService.UpdateStartLockKey(PluginTypeId))
            {
                rows.ListByPluginInstanceAsync(siblingInstanceId, Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                        [WorkloadInstance.Create(Guid.NewGuid(), siblingInstanceId, PluginTypeId, "agent", At)]));
            }

            return Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>());
        });

        var act = () => Service(db, initiator, Substitute.For<IDeploymentConsentStore>(), rows: rows, locks: locks)
            .InitiateWorkloadUpdateAsync(actorId, repositoryId, PluginTypeId, CandidateVersion, clickedInstanceId,
                new PluginRepositoryService.JudgedWorkloadUpdate(
                    new WorkloadWritePrecondition
                    {
                        RequirementsFingerprint = "clicked",
                        AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>(),
                    },
                    new Dictionary<string, WorkloadPrivilegeRequirements>()),
                null, null, isAutoUpdate: false, [clickedInstanceId], CancellationToken.None);

        var refusal = await act.Should().ThrowAsync<PluginInstallFailedException>();
        refusal.Which.Reason.Should().Be(PluginRepositoryService.InstallInProgressReason);
        refusal.Which.Message.Should().Contain("retry");
        await initiator.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default);
    }

    [Fact]
    public async Task A_sibling_only_blocker_does_not_echo_success_or_drop_clicked_parameters()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_sibling_only_blocker_does_not_echo_success_or_drop_clicked_parameters));
        Seed(db);
        var initiator = Substitute.For<IWorkloadUpdateInitiator, IWorkloadUpdateCohortInitiator>();
        var consent = Substitute.For<IDeploymentConsentStore>();
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        foreach (var id in new[] { clickedInstanceId, siblingInstanceId })
        {
            rows.ListByPluginInstanceAsync(id, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                    [WorkloadInstance.Create(Guid.NewGuid(), id, "cohort-agent", "agent", At)]));
        }
        ((IWorkloadUpdateCohortInitiator)initiator).InitiateCohortAsync(
                Arg.Any<WorkloadUpdateCohortInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateCohortInitiationResult
            {
                Outcome = WorkloadUpdateInitiationOutcome.AlreadyInProgress,
                Members = [new WorkloadUpdateCohortMemberIntent(siblingInstanceId, Guid.NewGuid(), 1)],
            });
        var member = (new PluginInstance(clickedInstanceId, PluginTypeId, "Cohort Agent", true, At),
            new PluginRepositoryService.JudgedWorkloadUpdate(
                new WorkloadWritePrecondition { RequirementsFingerprint = "clicked", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                new Dictionary<string, WorkloadPrivilegeRequirements>()),
            (IReadOnlyDictionary<string, string?>?)new Dictionary<string, string?> { ["port"] = "5541" },
            (IReadOnlyList<string>?)null);
        var sibling = (new PluginInstance(siblingInstanceId, PluginTypeId, "Cohort Agent", true, At),
            new PluginRepositoryService.JudgedWorkloadUpdate(
                new WorkloadWritePrecondition { RequirementsFingerprint = "sibling", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                new Dictionary<string, WorkloadPrivilegeRequirements>()),
            (IReadOnlyDictionary<string, string?>?)null,
            (IReadOnlyList<string>?)null);

        var act = () => Service(db, initiator, consent, rows: rows).InitiateWorkloadUpdateCohortAsync(
            actorId, Repository(), Release(), repositoryId, PluginTypeId, CandidateVersion, clickedInstanceId,
            [member, sibling], new Dictionary<string, string?> { ["port"] = "5541" }, null,
            new PluginGrant(repositoryId, PluginTypeId, [DeploymentGrantPrecedence.DeployCode], [], [], At),
            new Dictionary<string, WorkloadPrivilegeRequirements>(), new Dictionary<string, IReadOnlyList<string>>(),
            isAutoUpdate: false, CancellationToken.None);

        var refusal = await act.Should().ThrowAsync<PluginInstallFailedException>();
        refusal.Which.Reason.Should().Be(PluginRepositoryService.UpdateAlreadyInProgressReason);
        await ((IWorkloadUpdateCohortInitiator)initiator).Received(1).InitiateCohortAsync(
            Arg.Is<WorkloadUpdateCohortInitiationRequest>(request =>
                request.Members[0].GroupInstanceId == clickedInstanceId
                && request.Members[0].OperatorParameters!["port"] == "5541"),
            Arg.Any<CancellationToken>());
        await consent.DidNotReceiveWithAnyArgs().WidenProfileAsync(default, default!, default!, default, default);
    }

    private void Seed(ReeveDbContext db, string? manifestJson = null)
    {
        db.PluginRepositories.Add(Repository());
        db.PluginRepositoryReleases.Add(Release(manifestJson));
        db.PluginInstances.AddRange(
            new PluginInstance(clickedInstanceId, PluginTypeId, "Cohort Agent", true, At),
            new PluginInstance(siblingInstanceId, PluginTypeId, "Cohort Agent", true, At.AddSeconds(1)),
            new PluginInstance(instanceWithoutWorkloadsId, PluginTypeId, "Cohort Agent", true, At.AddSeconds(2)));
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, PluginTypeId, "1.0.0", actorId, At));
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private PluginRepositoryService Service(ReeveDbContext db, IWorkloadUpdateInitiator initiator,
        IDeploymentConsentStore consent, IHostBuildConsensus? hostBuilds = null,
        IWorkloadInstanceRepository? rows = null, IWorkloadRequirementsService? requirements = null,
        Reeve.Application.Repositories.IOciArtifactClient? ociClient = null,
        IClusterMutexProvider? locks = null,
        Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator? attachmentEvaluator = null,
        Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService? attachmentEnumeration = null,
        bool approver = false)
    {
        var pluginOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example"] }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(approver
                ? [PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove]
                : [PermissionCodes.IntegrationsManage]));
        var lockProvider = locks;
        if (lockProvider is null)
        {
            lockProvider = Substitute.For<IClusterMutexProvider>();
            lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));
        }
        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(), consent, authz, Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            lockProvider, pluginOptions, Substitute.For<ISystemClock>(),
            new GitHubPluginProvider(httpFactory, pluginOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient ?? Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(), hostPolicy,
            Substitute.For<IWasmHotInstaller>(), Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(), pluginOptions,
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(), initiator, rows ?? Substitute.For<IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            attachmentEvaluator ?? Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            attachmentEnumeration ?? Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new NoOpCompatibilityEnforcer(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(), new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds ?? Substitute.For<IHostBuildConsensus>(), Substitute.For<IPluginRollFleetGate>(),
            Substitute.For<IActivePluginUpdates>(), new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(), null, requirements, null, null,
            NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private PluginRepository Repository() => new(repositoryId, "registry.example/cohort-agent", "Cohort Agent", null,
        true, PluginRepositoryProvider.Oci, actorId, At);

    private PluginRepositoryRelease Release(string? manifestJson = null) => new(Guid.NewGuid(), repositoryId, CandidateVersion, At,
        manifestJson ?? ManifestJson, "registry.example/cohort-agent:2.0.0", LayerDigest, false, At);

    private static WorkloadRequirementsResult RequirementsFound(
        bool privileged = false, WorkloadNetworkMode networkMode = WorkloadNetworkMode.Cluster)
        => WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
        {
            After = new Dictionary<string, WorkloadPrivilegeRequirements>
            {
                ["agent"] = new() { Kind = WorkloadKind.Service, NetworkMode = networkMode, Privileged = privileged },
            },
            Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
            AddedWorkloadIds = [],
            RemovedWorkloadIds = [],
            Fingerprint = "requirements-fingerprint",
        });

    private static byte[] BuildTarWithRealAssembly()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "Fixtures", "PluginWithDuplicateId", "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithDuplicateId.dll"));
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, DllAssetName);
            using var assembly = File.OpenRead(path);
            entry.DataStream = assembly;
            writer.WriteEntry(entry);
        }
        return output.ToArray();
    }
}
