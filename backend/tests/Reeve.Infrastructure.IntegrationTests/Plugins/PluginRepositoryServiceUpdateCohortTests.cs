using Reeve.Infrastructure.Tests.Plugins;
using System.Formats.Tar;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Operations;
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

    private static readonly string ManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{CandidateVersion}}",
      "displayName": "Cohort Agent",
      "dllAssetName": "{{DllAssetName}}",
      "minSdkVersion": "{{DeclaredManifests.MinSdkVersion}}",
      "declared": {{PluginFixtureEntry.DeclaredSection}},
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
        TestPoolRows.AddDefault(db);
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

        var response = await Service(db, initiator, consent, rows: rows, requirements: requirements, ociClient: puller,
            attachmentEvaluator: evaluator, attachmentEnumeration: enumeration, approver: true).InstallAsync(
            actorId, repositoryId,
            new InstallPluginFromRepositoryRequest(CandidateVersion, "Cohort Agent", WorkloadConsentAcknowledged: true,
                AcknowledgedAnomalies: ["unsigned_install"], DeploymentParameters: OnNetworks("lan-b"),
                InstanceId: clickedInstanceId),
            cancellationToken: CancellationToken.None);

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
        TestPoolRows.AddDefault(db);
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
            cancellationToken: CancellationToken.None);

        response.WorkloadUpdateIntentId.Should().Be(clickedIntentId);
        (await db.PluginOperations.AsNoTracking().SingleAsync()).Should().Match<PluginOperation>(operation =>
            operation.Phase == PluginOperationPhase.UpdatingContainers
            && operation.WorkloadUpdateIntentId == clickedIntentId
            && operation.FinishedUtc == null);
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
    public async Task A_changed_workload_instance_set_refuses_before_cohort_and_consent()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_changed_workload_instance_set_refuses_before_cohort_and_consent));
        TestPoolRows.AddDefault(db);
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
                new JudgedWorkloadUpdate(
                    new WorkloadWritePrecondition { RequirementsFingerprint = "clicked", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                    new Dictionary<string, WorkloadPrivilegeRequirements>()),
                (IReadOnlyDictionary<string, string?>?)new Dictionary<string, string?> { ["port"] = "5541" },
                (IReadOnlyList<string>?)null),
            (new PluginInstance(siblingInstanceId, PluginTypeId, "Cohort Agent", true, At),
                new JudgedWorkloadUpdate(
                    new WorkloadWritePrecondition { RequirementsFingerprint = "sibling", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                    new Dictionary<string, WorkloadPrivilegeRequirements>()),
                (IReadOnlyDictionary<string, string?>?)null,
                (IReadOnlyList<string>?)null),
        };

        var act = () => Service(db, initiator, consent, rows: rows).WorkloadUpdates.InitiateWorkloadUpdateCohortAsync(
            actorId, repositoryId, PluginTypeId, CandidateVersion, clickedInstanceId,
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
        TestPoolRows.AddDefault(db);
        Seed(db);
        var initiator = Substitute.For<IWorkloadUpdateInitiator>();
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.ListByPluginInstanceAsync(clickedInstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [WorkloadInstance.Create(Guid.NewGuid(), clickedInstanceId, PluginTypeId, "agent", At)]));
        rows.ListByPluginInstanceAsync(siblingInstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [WorkloadInstance.Create(Guid.NewGuid(), siblingInstanceId, PluginTypeId, "agent", At)]));
        rows.ListByPluginInstanceAsync(instanceWithoutWorkloadsId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));

        var act = () => Service(db, initiator, Substitute.For<IDeploymentConsentStore>(), rows: rows)
            .WorkloadUpdates.InitiateWorkloadUpdateAsync(actorId, repositoryId, PluginTypeId, CandidateVersion, clickedInstanceId,
                new JudgedWorkloadUpdate(
                    new WorkloadWritePrecondition
                    {
                        RequirementsFingerprint = "clicked",
                        AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>(),
                    },
                    new Dictionary<string, WorkloadPrivilegeRequirements>()),
                null, null, [clickedInstanceId], CancellationToken.None);

        var refusal = await act.Should().ThrowAsync<PluginInstallFailedException>();
        refusal.Which.Reason.Should().Be(PluginRepositoryService.InstallInProgressReason);
        refusal.Which.Message.Should().Contain("retry");
        await initiator.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default);
    }

    [Fact]
    public async Task A_sibling_only_blocker_does_not_echo_success_or_drop_clicked_parameters()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_sibling_only_blocker_does_not_echo_success_or_drop_clicked_parameters));
        TestPoolRows.AddDefault(db);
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
            new JudgedWorkloadUpdate(
                new WorkloadWritePrecondition { RequirementsFingerprint = "clicked", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                new Dictionary<string, WorkloadPrivilegeRequirements>()),
            (IReadOnlyDictionary<string, string?>?)new Dictionary<string, string?> { ["port"] = "5541" },
            (IReadOnlyList<string>?)null);
        var sibling = (new PluginInstance(siblingInstanceId, PluginTypeId, "Cohort Agent", true, At),
            new JudgedWorkloadUpdate(
                new WorkloadWritePrecondition { RequirementsFingerprint = "sibling", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                new Dictionary<string, WorkloadPrivilegeRequirements>()),
            (IReadOnlyDictionary<string, string?>?)null,
            (IReadOnlyList<string>?)null);

        var act = () => Service(db, initiator, consent, rows: rows).WorkloadUpdates.InitiateWorkloadUpdateCohortAsync(
            actorId, repositoryId, PluginTypeId, CandidateVersion, clickedInstanceId,
            [member, sibling], new Dictionary<string, string?> { ["port"] = "5541" }, null,
            new PluginGrant(repositoryId, PluginTypeId, [DeploymentGrantPrecedence.DeployCode], [], [], At),
            new Dictionary<string, WorkloadPrivilegeRequirements>(), new Dictionary<string, IReadOnlyList<string>>(),
            isAutoUpdate: false, CancellationToken.None);

        var refusal = await act.Should().ThrowAsync<PluginInstallFailedException>();
        refusal.Which.Reason.Should().Be(PluginRepositoryService.UpdateAlreadyInProgressReason);
        refusal.Which.Message.Should().Contain("or abandon it");
        await ((IWorkloadUpdateCohortInitiator)initiator).Received(1).InitiateCohortAsync(
            Arg.Is<WorkloadUpdateCohortInitiationRequest>(request =>
                request.Members[0].GroupInstanceId == clickedInstanceId
                && request.Members[0].OperatorParameters!["port"] == "5541"),
            Arg.Any<CancellationToken>());
        await consent.DidNotReceiveWithAnyArgs().WidenProfileAsync(default, default!, default!, default, default);
    }

    [Fact]
    public async Task An_error_after_the_containers_started_leaves_the_operation_to_the_upkeep()
    {
        const string database = nameof(An_error_after_the_containers_started_leaves_the_operation_to_the_upkeep);
        await using var db = TestDbContextFactory.Create(database);
        TestPoolRows.AddDefault(db);
        Seed(db);
        var activeUpdates = Substitute.For<IActivePluginUpdates>();
        RolloutIs(activeUpdates, PluginUpdateOutcomeState.InProgress);
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(
                Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.update.workload_intent_started"),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The audit store does not answer."));

        var install = () => StartedUpdateAsync(db, activeUpdates: activeUpdates, auditWriter: audit);

        await install.Should().ThrowAsync<InvalidOperationException>();
        var open = await db.PluginOperations.AsNoTracking().SingleAsync();
        open.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        open.FinishedUtc.Should().BeNull();

        RolloutIs(activeUpdates, PluginUpdateOutcomeState.Completed);
        await LookAsUpkeepAsync(database, activeUpdates);

        (await db.PluginOperations.AsNoTracking().SingleAsync()).Phase.Should().Be(PluginOperationPhase.Done);
    }

    [Fact]
    public async Task An_update_that_fails_before_its_containers_start_ends_the_operation_at_once()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_that_fails_before_its_containers_start_ends_the_operation_at_once));
        TestPoolRows.AddDefault(db);
        Seed(db);

        var install = () => StartedUpdateAsync(db, readableRequirements: false);

        await install.Should().ThrowAsync<PluginInstallFailedException>();
        var operation = await db.PluginOperations.AsNoTracking().SingleAsync();
        operation.Phase.Should().Be(PluginOperationPhase.Failed);
        operation.ReasonCode.Should().Be(PluginRepositoryService.DeploymentInfeasibleReason);
        operation.FinishedUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task A_wait_for_the_containers_that_cannot_be_written_still_answers_with_the_update()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_wait_for_the_containers_that_cannot_be_written_still_answers_with_the_update));
        TestPoolRows.AddDefault(db);
        Seed(db);

        var response = await StartedUpdateAsync(db, operations: UnwritableWait(db, new InvalidOperationException("The store does not answer.")));

        response.WorkloadUpdateIntentId.Should().Be(clickedIntentId);
        (await db.PluginOperations.AsNoTracking().SingleAsync()).FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task An_operation_the_upkeep_ended_first_does_not_fail_the_install()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_operation_the_upkeep_ended_first_does_not_fail_the_install));
        TestPoolRows.AddDefault(db);
        Seed(db);
        var operations = UnwritableWait(db, new Reeve.Infrastructure.Plugins.Operations.PluginOperationEndedException());

        var response = await StartedUpdateAsync(db, operations: operations);

        response.WorkloadUpdateIntentId.Should().Be(clickedIntentId);
        await operations.DidNotReceiveWithAnyArgs().FailAsync(default, default!, default!, default);
    }

    private static Reeve.Infrastructure.Plugins.Operations.IPluginOperations UnwritableWait(ReeveDbContext db, Exception fault)
    {
        var stored = new Reeve.Tests.Shared.StoredPluginOperations(db);
        var operations = Substitute.For<Reeve.Infrastructure.Plugins.Operations.IPluginOperations>();
        operations.BeginAsync(default!, default).ReturnsForAnyArgs(call =>
            stored.BeginAsync(call.Arg<Reeve.Infrastructure.Plugins.Operations.PluginOperationStart>(), call.Arg<CancellationToken>()));
        operations.EnterPoolAsync(default, default).ReturnsForAnyArgs(call =>
            stored.EnterPoolAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
        operations.AwaitContainersAsync(default, default, default).ReturnsForAnyArgs(Task.FromException(fault));
        return operations;
    }

    private Task<InstallPluginFromRepositoryResponse> StartedUpdateAsync(
        ReeveDbContext db,
        Reeve.Infrastructure.Plugins.Operations.IPluginOperations? operations = null,
        IActivePluginUpdates? activeUpdates = null,
        IAuditWriter? auditWriter = null,
        bool readableRequirements = true)
    {
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.ListByPluginInstanceAsync(clickedInstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [WorkloadInstance.Create(Guid.NewGuid(), clickedInstanceId, PluginTypeId, "agent", At)]));
        foreach (var id in new[] { siblingInstanceId, instanceWithoutWorkloadsId })
        {
            rows.ListByPluginInstanceAsync(id, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        }

        var requirements = Substitute.For<IWorkloadRequirementsService>();
        requirements.ForUpdateAsync(Arg.Any<Guid>(), CandidateVersion,
                Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(RequirementsFound()));
        var initiator = Substitute.For<IWorkloadUpdateInitiator>();
        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateInitiationResult { Outcome = WorkloadUpdateInitiationOutcome.Started, IntentId = clickedIntentId });
        var consent = Substitute.For<IDeploymentConsentStore>();
        consent.WidenProfileAsync(repositoryId, PluginTypeId, Arg.Any<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var puller = Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
        puller.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));

        return Service(db, initiator, consent, rows: rows, requirements: readableRequirements ? requirements : null, ociClient: puller,
            operations: operations, activeUpdates: activeUpdates, auditWriter: auditWriter).InstallAsync(
            actorId, repositoryId,
            new InstallPluginFromRepositoryRequest(CandidateVersion, "Cohort Agent",
                AcknowledgedAnomalies: ["unsigned_install"], InstanceId: clickedInstanceId),
            cancellationToken: CancellationToken.None);
    }

    private static void RolloutIs(IActivePluginUpdates updates, PluginUpdateOutcomeState state) =>
        updates.RolloutOutcomeAsync(PluginTypeId, CandidateVersion, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(state, "1.0.0", CandidateVersion, null));

    private static async Task LookAsUpkeepAsync(string database, IActivePluginUpdates updates)
    {
        await using var store = TestDbContextFactory.Create(database, ensureFresh: false);
        await using var services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(database, ensureFresh: false))
            .AddSingleton(updates)
            .AddScoped(scope => new PluginUpkeepGrants(
                scope.GetRequiredService<ReeveDbContext>(), updates, new GrantDeploymentConsentStore(scope.GetRequiredService<ReeveDbContext>()),
                Substitute.For<IWorkloadConsentEnforcer>(), Substitute.For<IAuditWriter>(), Substitute.For<IClusterBus>(),
                TimeProvider.System, NullLogger<PluginUpkeepGrants>.Instance))
            .BuildServiceProvider();
        var upkeep = new PluginUpkeepOperations(
            services.GetRequiredService<IServiceScopeFactory>(),
            new StoredPluginOperations(store),
            new FakeBackendReplicas("replica-2"),
            new SettableConfigView<UpkeepState>(UpkeepStates.Of(operationsOpen: true)),
            NullLogger<PluginUpkeepOperations>.Instance);

        await upkeep.SettleAsync(CancellationToken.None);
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

    internal static PluginRepositoryService Service(ReeveDbContext db, IWorkloadUpdateInitiator initiator,
        IDeploymentConsentStore consent,
        IWorkloadInstanceRepository? rows = null, IWorkloadRequirementsService? requirements = null,
        Reeve.Application.Repositories.IOciArtifactClient? ociClient = null,
        Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator? attachmentEvaluator = null,
        Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService? attachmentEnumeration = null,
        bool approver = false,
        System.Net.Http.IHttpClientFactory? httpFactory = null,
        Reeve.Infrastructure.Plugins.Operations.IPluginOperations? operations = null,
        IActivePluginUpdates? activeUpdates = null,
        IAuditWriter? auditWriter = null)
    {
        var pluginOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example"] }));
        httpFactory ??= Substitute.For<System.Net.Http.IHttpClientFactory>();
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(approver
                ? [PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove]
                : [PermissionCodes.IntegrationsManage]));
        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(), consent, authz, auditWriter ?? Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(), pluginOptions, Substitute.For<ISystemClock>(),
            new GitHubPluginProvider(httpFactory, pluginOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient ?? Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(), hostPolicy,
            Substitute.For<IPluginTypeView>(), Reeve.Tests.Shared.TestPluginRegistry.Of(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(), initiator, rows ?? Substitute.For<IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            attachmentEvaluator ?? Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            attachmentEnumeration ?? Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(), new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            activeUpdates ?? Substitute.For<IActivePluginUpdates>(), null, requirements, null, null,
            NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            operations: operations ?? new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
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
