using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Controllers;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using LibraryProbeResult = Reeve.Workloads.Abstractions.Contracts.WorkloadProviderProbeResult;
using WorkloadProviderProbeResult = Reeve.Contracts.Workloads.WorkloadProviderProbeResult;
using Xunit;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadOrchestratorSettingsControllerTests
{
    private static readonly Guid ActorId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public void Test_requires_workloads_approve()
    {
        PolicyOn(nameof(WorkloadOrchestratorSettingsController.Test))
            .Should().Be(PermissionCodes.WorkloadsApprove);
    }

    [Fact]
    public void No_controller_action_relaxes_the_gate_with_allow_anonymous()
    {
        typeof(WorkloadOrchestratorSettingsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Test_delegates_to_service_with_requested_provider()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        var probeResult = new LibraryProbeResult { Provider = KubernetesProvider.Id, ProbeAvailable = false, CanListNodes = true };
        service.TestAsync(KubernetesProvider.Id, Arg.Any<CancellationToken>()).Returns(probeResult);
        var controller = CreateController(service);

        var result = await controller.Test(KubernetesProvider.Id, CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<WorkloadProviderProbeResult>().Which.Should().BeEquivalentTo(probeResult);
        await service.Received(1).TestAsync(KubernetesProvider.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Test_manual_probes_the_stored_external_url_and_reports_the_upgrade_outcome()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.TestAsync(ManualProvider.Id, Arg.Any<CancellationToken>())
            .Returns(new LibraryProbeResult { Provider = ManualProvider.Id, ProbeAvailable = false });
        var upgrade = Substitute.For<Reeve.Infrastructure.Workloads.HostBootstrap.IGatewayUpgradeProbe>();
        upgrade.TryUpgradeAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(Reeve.Infrastructure.Workloads.HostBootstrap.GatewayUpgradeOutcome.ReachableNoUpgrade("no upgrade"));
        var controller = CreateController(
            service,
            gatewaySettings: Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.Reader("ws://gw.example:8080"),
            manualGatewayProbe: new Reeve.Infrastructure.Workloads.HostBootstrap.ManualGatewayProbe(
                upgrade, Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Workloads.HostBootstrap.ManualGatewayProbe>.Instance));

        var result = await controller.Test(ManualProvider.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadProviderProbeResult>().Subject;
        body.ProbeAvailable.Should().BeTrue();
        body.GatewayReachable.Should().BeTrue();
        body.WebSocketUpgradeSupported.Should().BeFalse();
        body.Message.Should().Be("no upgrade");
        body.Warnings.Should().ContainSingle().Which.Should().Contain("non-TLS");
        await upgrade.Received(1).TryUpgradeAsync(
            Arg.Is<Uri>(u => u.Host == "gw.example" && u.Port == 8080), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Test_manual_reports_an_unchecked_upgrade_as_null_rather_than_a_verdict()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.TestAsync(ManualProvider.Id, Arg.Any<CancellationToken>())
            .Returns(new LibraryProbeResult { Provider = ManualProvider.Id, ProbeAvailable = false });
        var controller = CreateController(
            service,
            gatewaySettings: Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.Reader("ws://gw.example:8080"),
            manualGatewayProbe: Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.ManualProbe(
                Reeve.Infrastructure.Workloads.HostBootstrap.GatewayUpgradeOutcome.ReachableUpgradeUnchecked("unchecked")));

        var result = await controller.Test(ManualProvider.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadProviderProbeResult>().Subject;
        body.GatewayReachable.Should().BeTrue();
        body.WebSocketUpgradeSupported.Should().BeNull();
    }

    [Fact]
    public async Task Test_docker_puts_a_loopback_gateway_warning_before_the_library_s_warnings()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.TestAsync(DockerProvider.Id, Arg.Any<CancellationToken>())
            .Returns(new LibraryProbeResult { Provider = DockerProvider.Id, ProbeAvailable = true, Warnings = ["registry: slow"] });
        var controller = CreateController(
            service, gatewaySettings: Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.Reader(dockerGatewayUrl: "ws://127.0.0.1:8080"));

        var result = await controller.Test(DockerProvider.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadProviderProbeResult>().Subject;
        body.Warnings.Should().HaveCount(2);
        body.Warnings![0].Should().StartWith($"{Reeve.Infrastructure.Workloads.HostBootstrap.DockerGatewayUrlChecks.LoopbackCheckId}: ");
        body.Warnings[1].Should().Be("registry: slow");
    }

    [Fact]
    public async Task Test_docker_adds_nothing_when_the_library_ran_no_preflight_or_the_url_is_routable()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.TestAsync(DockerProvider.Id, Arg.Any<CancellationToken>())
            .Returns(new LibraryProbeResult { Provider = DockerProvider.Id, ProbeAvailable = false, Warnings = null });
        var faulted = await CreateController(
                service, gatewaySettings: Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.Reader(dockerGatewayUrl: "ws://127.0.0.1:8080"))
            .Test(DockerProvider.Id, CancellationToken.None);
        service.TestAsync(DockerProvider.Id, Arg.Any<CancellationToken>())
            .Returns(new LibraryProbeResult { Provider = DockerProvider.Id, ProbeAvailable = true, Warnings = [] });
        var routable = await CreateController(
                service, gatewaySettings: Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.Reader(dockerGatewayUrl: "ws://reeve-backend:8080"))
            .Test(DockerProvider.Id, CancellationToken.None);

        faulted.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WorkloadProviderProbeResult>()
            .Which.Warnings.Should().BeNull();
        routable.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WorkloadProviderProbeResult>()
            .Which.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task GatewayStatus_returns_live_sessions_from_the_registry_and_failures_from_diagnostics()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        var reader = Substitute.For<IWorkloadSessionDiagnosticsReader>();
        var registry = Substitute.For<IWorkloadSessionRegistry>();

        var liveInstance = Guid.NewGuid();
        var session = new WorkloadSessionInfo(
            liveInstance, Guid.NewGuid(), "sha256:spec", new ProtocolRange("1.0", "1.0"), "2.3.4", null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(5));
        registry.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(new IReadOnlyList<WorkloadSessionInfo>[] { new[] { session } }[0]);

        var failInstance = Guid.NewGuid();
        var aggregate = new WorkloadGatewayStatusAggregate(
            RecentHandshakeFailures: new[]
            {
                new WorkloadHandshakeFailureView(
                    failInstance, WorkloadSessionAttemptState.Unauthorized401BadToken, "revoked", DateTimeOffset.UnixEpoch,
                    WorkloadSessionDisconnectCause.ServerRevokedToken, DateTimeOffset.UnixEpoch),
            },
            LastSeenConnectedCount: 3,
            TotalInstancesWithDiagnostics: 4);
        reader.GetGatewayStatusAsync(Arg.Any<CancellationToken>()).Returns(aggregate);

        var controller = CreateController(service, reader, registry);

        var result = await controller.GatewayStatus(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadGatewayStatusResponse>().Subject;
        body.LiveSessionCount.Should().Be(1);
        body.LiveSessions.Should().ContainSingle().Which.InstanceId.Should().Be(liveInstance);
        body.LiveSessions[0].AppVersion.Should().Be("2.3.4");
        body.RecentHandshakeFailures.Should().ContainSingle().Which.InstanceId.Should().Be(failInstance);
        body.RecentHandshakeFailures[0].LastAttemptState.Should().Be("Unauthorized401BadToken");
        body.RecentHandshakeFailures[0].LastDisconnectCause.Should().Be("ServerRevokedToken");
        body.LastSeenConnectedFromDiagnostics.Should().Be(3);
        body.TotalInstancesWithDiagnostics.Should().Be(4);
    }

    [Fact]
    public async Task GatewayStatus_on_an_idle_system_returns_empty_lists_and_zero_counts_not_an_error()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        var reader = Substitute.For<IWorkloadSessionDiagnosticsReader>();
        var registry = Substitute.For<IWorkloadSessionRegistry>();
        registry.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkloadSessionInfo>());
        reader.GetGatewayStatusAsync(Arg.Any<CancellationToken>()).Returns(WorkloadGatewayStatusAggregate.Empty);

        var result = await CreateController(service, reader, registry).GatewayStatus(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadGatewayStatusResponse>().Subject;
        body.LiveSessions.Should().BeEmpty();
        body.LiveSessionCount.Should().Be(0);
        body.RecentHandshakeFailures.Should().BeEmpty();
        body.LastSeenConnectedFromDiagnostics.Should().Be(0);
        body.TotalInstancesWithDiagnostics.Should().Be(0);
    }

    [Fact]
    public async Task Get_gateway_answers_the_three_urls_the_row_holds()
    {
        var row = new GatewaySettingsRow("ws://docker", "ws://kubernetes", null, "ws://manual");

        var result = await CreateController(
                gatewaySettings: Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.Answering(row))
            .GetGateway(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadGatewaySettingsDto>().Subject;
        body.DockerGatewayUrl.Should().Be(row.DockerGatewayUrl);
        body.KubernetesGatewayUrl.Should().Be(row.KubernetesGatewayUrl);
        body.ManualExternalGatewayUrl.Should().Be(row.ManualExternalGatewayUrl);
    }

    [Theory]
    [InlineData(nameof(WorkloadOrchestratorSettingsController.SaveProvider))]
    [InlineData(nameof(WorkloadOrchestratorSettingsController.SaveSelection))]
    [InlineData(nameof(WorkloadOrchestratorSettingsController.SetReconciliationPaused))]
    public void Every_write_requires_workloads_approve(string action)
    {
        PolicyOn(action).Should().Be(PermissionCodes.WorkloadsApprove);
    }

    [Fact]
    public async Task Get_answers_both_records_with_the_secrets_masked()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.GetAsync(Arg.Any<CancellationToken>()).Returns(SampleResponse());
        var stored = new WorkloadProvidersConfig { Providers = Entries("""{"kubeconfig":"real-secret","namespace":"reeve"}""") };
        var rules = Substitute.For<IWorkloadOrchestratorSettingsRules>();
        rules.Mask(Arg.Any<WorkloadOrchestratorSettings>())
            .Returns(call => call.Arg<WorkloadOrchestratorSettings>() with { Providers = Entries("""{"kubeconfig":"***","namespace":"reeve"}""") });
        var selection = new WorkloadOrchestratorConfig { Provider = KubernetesProvider.Id };

        var result = await CreateController(
                service, rules: rules, providers: FeatureOf(stored), orchestrator: FeatureOf(selection))
            .Get(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadSettingsResponse>().Subject;
        var masked = body.WorkloadProviders.Should().BeOfType<WorkloadProvidersConfig>().Subject;
        masked.Providers[KubernetesProvider.Id].GetProperty("kubeconfig").GetString().Should().Be("***");
        masked.Providers[KubernetesProvider.Id].GetProperty("namespace").GetString().Should().Be("reeve");
        body.WorkloadOrchestrator.Should().BeSameAs(selection);
    }

    [Theory]
    [InlineData(PermissionCodes.IntegrationsView, false)]
    [InlineData(PermissionCodes.IntegrationsManage, true)]
    [InlineData(PermissionCodes.WorkloadsApprove, true)]
    public async Task Get_carries_the_provider_values_only_to_those_who_may_change_workloads(string held, bool carried)
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.GetAsync(Arg.Any<CancellationToken>()).Returns(SampleResponse());
        var stored = new WorkloadProvidersConfig { Providers = Entries("""{"namespace":"reeve"}""") };
        var selection = new WorkloadOrchestratorConfig { Provider = KubernetesProvider.Id };

        var managed = Substitute.For<Reeve.Infrastructure.Workloads.ManagedState.IWorkloadManagedStateReader>();
        managed.ReadAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadManagedState
        {
            Orchestrator = new WorkloadManagedFeatureState { Feature = "workload-orchestrator" },
        });

        var result = await CreateController(
                service, providers: FeatureOf(stored), orchestrator: FeatureOf(selection), managedState: managed, held: held)
            .Get(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadSettingsResponse>().Subject;
        body.EffectiveProvider.Should().Be(ManualProvider.Id);
        (body.WorkloadProviders is not null).Should().Be(carried);
        (body.WorkloadOrchestrator is not null).Should().Be(carried);
        (body.Managed is not null).Should().Be(carried);
    }

    [Fact]
    public async Task Get_lists_each_provider_s_feature_support_without_the_replica_count()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.GetAsync(Arg.Any<CancellationToken>()).Returns(SampleResponse() with
        {
            Providers =
            [
                new WorkloadProviderInfo
                {
                    Provider = KubernetesProvider.Id,
                    CompiledIn = true,
                    Features = Reeve.Workloads.Abstractions.Providers.WorkloadFeatures.All.ToDictionary(
                        Reeve.Workloads.Abstractions.Providers.WorkloadFeatures.Wire,
                        KubernetesProvider.Descriptor.SupportOf,
                        StringComparer.Ordinal),
                },
            ],
        });

        var result = await CreateController(service).Get(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadSettingsResponse>().Subject;
        var features = body.Providers.Should().ContainSingle().Subject.Features;
        features.Should().NotContainKey("workload.replicas");
        features.Should().Contain("health.http", Reeve.Workloads.Abstractions.Providers.WorkloadFeatureSupport.Supported);
    }

    [Fact]
    public async Task Get_carries_the_managed_state_the_reader_answers()
    {
        var managed = new WorkloadManagedState
        {
            Orchestrator = new WorkloadManagedFeatureState { Feature = "workload-orchestrator" },
            SwitchPending = new WorkloadProviderSwitchPendingState { DeclaredTarget = "kubernetes", ActiveProvider = "docker" },
        };
        var reader = Substitute.For<Reeve.Infrastructure.Workloads.ManagedState.IWorkloadManagedStateReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(managed);

        var result = await CreateController(Served(), managedState: reader).Get(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WorkloadSettingsResponse>().Which.Managed.Should().BeSameAs(managed);
    }

    [Fact]
    public async Task Get_omits_the_managed_state_when_neither_feature_is_managed()
    {
        var result = await CreateController(Served()).Get(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadSettingsResponse>().Subject;
        body.Managed.Should().BeNull();
        JsonSerializer.Serialize(body).Should().NotContain("\"managed\"");
    }

    [Theory]
    [InlineData(true, "paused")]
    [InlineData(false, "resumed")]
    public async Task Setting_or_clearing_the_pause_logs_one_information_line(bool paused, string word)
    {
        var lines = new List<string>();
        var controller = CreateController(logger: new CapturedInformation(lines));

        await controller.SetReconciliationPaused(new WorkloadReconciliationPausedRequest { Paused = paused }, CancellationToken.None);

        lines.Should().ContainSingle().Which.Should().Contain(word);
    }

    [Fact]
    public async Task A_refused_pause_logs_nothing()
    {
        var lines = new List<string>();
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        writer.SetReconciliationPausedAsync(Arg.Any<bool>(), cancellationToken: Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("no")));
        var controller = CreateController(orchestratorSettingsWriter: writer, logger: new CapturedInformation(lines));

        var pause = () => controller.SetReconciliationPaused(new WorkloadReconciliationPausedRequest { Paused = true }, CancellationToken.None);

        await pause.Should().ThrowAsync<InvalidOperationException>();
        lines.Should().BeEmpty();
    }

    private sealed class CapturedInformation(List<string> lines) : Microsoft.Extensions.Logging.ILogger<WorkloadOrchestratorSettingsController>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Information)
            {
                lines.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task The_pause_still_works_with_both_features_managed_while_the_selection_save_is_refused()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        var managedProviders = Substitute.For<Reeve.Application.Configuration.IFeatureConfig<WorkloadProvidersConfig>>();
        var managedOrchestrator = Substitute.For<Reeve.Application.Configuration.IFeatureConfig<WorkloadOrchestratorConfig>>();
        managedOrchestrator.When(feature => feature.EnsureWritable()).Do(_ => throw new FeatureManagedException("workload-orchestrator"));
        var controller = CreateController(orchestratorSettingsWriter: writer, providers: managedProviders, orchestrator: managedOrchestrator);

        var paused = await controller.SetReconciliationPaused(new WorkloadReconciliationPausedRequest { Paused = true }, CancellationToken.None);
        var save = () => controller.SaveSelection(new WorkloadOrchestratorConfig { Provider = ManualProvider.Id }, CancellationToken.None);

        paused.Result.Should().BeOfType<OkObjectResult>();
        await writer.Received(1).SetReconciliationPausedAsync(true, cancellationToken: Arg.Any<CancellationToken>());
        await save.Should().ThrowAsync<FeatureManagedException>();
    }

    [Fact]
    public async Task Get_with_nothing_stored_answers_the_defaults()
    {
        var service = Served();
        var rules = Substitute.For<IWorkloadOrchestratorSettingsRules>();
        rules.Mask(Arg.Any<WorkloadOrchestratorSettings>()).Returns(call => call.Arg<WorkloadOrchestratorSettings>());

        var result = await CreateController(service, rules: rules, providers: FeatureOf<WorkloadProvidersConfig>(null), orchestrator: FeatureOf<WorkloadOrchestratorConfig>(null))
            .Get(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadSettingsResponse>().Subject;
        body.WorkloadProviders.Should().BeOfType<WorkloadProvidersConfig>().Which.Providers.Should().BeEmpty();
        body.WorkloadOrchestrator.Should().BeEquivalentTo(new WorkloadOrchestratorConfig());
        body.ReconciliationPaused.Should().BeFalse();
    }

    [Fact]
    public async Task Saving_a_provider_hands_the_writer_that_entry_only_and_answers_the_settings()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        var entry = JsonElement.Parse("""{"namespace":"reeve-next"}""");

        var result = await CreateController(orchestratorSettingsWriter: writer).SaveProvider(KubernetesProvider.Id, entry, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WorkloadSettingsResponse>();
        await writer.Received(1).SaveProviderEntryAsync(KubernetesProvider.Id, entry, Arg.Any<CancellationToken>());
        await writer.DidNotReceiveWithAnyArgs().SaveSelectionAsync(default!, default);
        await writer.DidNotReceiveWithAnyArgs().SetReconciliationPausedAsync(default, cancellationToken: default);
    }

    [Fact]
    public async Task Saving_the_selection_hands_the_writer_the_selection_only()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        var selection = new WorkloadOrchestratorConfig { Provider = ManualProvider.Id };

        var result = await CreateController(orchestratorSettingsWriter: writer).SaveSelection(selection, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await writer.Received(1).SaveSelectionAsync(selection, Arg.Any<CancellationToken>());
        await writer.DidNotReceiveWithAnyArgs().SaveProviderEntryAsync(default, default, default);
        await writer.DidNotReceiveWithAnyArgs().SetReconciliationPausedAsync(default, cancellationToken: default);
    }

    [Fact]
    public async Task Pausing_hands_the_writer_the_pause_only()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();

        var result = await CreateController(orchestratorSettingsWriter: writer)
            .SetReconciliationPaused(new WorkloadReconciliationPausedRequest { Paused = true }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await writer.Received(1).SetReconciliationPausedAsync(true, cancellationToken: Arg.Any<CancellationToken>());
        await writer.DidNotReceiveWithAnyArgs().SaveProviderEntryAsync(default, default, default);
        await writer.DidNotReceiveWithAnyArgs().SaveSelectionAsync(default!, default);
    }

    [Fact]
    public async Task A_managed_feature_refuses_the_provider_and_selection_writes_before_anything_is_saved()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        var managed = FeatureOf<WorkloadProvidersConfig>(null);
        managed.When(feature => feature.EnsureWritable()).Throw(new FeatureManagedException(FeatureKeys.WorkloadProviders));
        var managedSelection = FeatureOf<WorkloadOrchestratorConfig>(null);
        managedSelection.When(feature => feature.EnsureWritable()).Throw(new FeatureManagedException(FeatureKeys.WorkloadOrchestrator));
        var controller = CreateController(orchestratorSettingsWriter: writer, providers: managed, orchestrator: managedSelection);

        Action provider = () => _ = controller.SaveProvider(KubernetesProvider.Id, JsonElement.Parse("{}"), CancellationToken.None);
        Action selection = () => _ = controller.SaveSelection(new WorkloadOrchestratorConfig(), CancellationToken.None);

        provider.Should().Throw<FeatureManagedException>().Which.Feature.Should().Be(FeatureKeys.WorkloadProviders);
        selection.Should().Throw<FeatureManagedException>().Which.Feature.Should().Be(FeatureKeys.WorkloadOrchestrator);
        await writer.DidNotReceiveWithAnyArgs().SaveProviderEntryAsync(default, default, default);
        await writer.DidNotReceiveWithAnyArgs().SaveSelectionAsync(default!, default);
    }

    [Fact]
    public async Task The_pause_is_saved_whatever_state_the_other_features_are_in()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        var managed = FeatureOf<WorkloadProvidersConfig>(null);
        managed.When(feature => feature.EnsureWritable()).Throw(new FeatureManagedException(FeatureKeys.WorkloadProviders));
        var managedSelection = FeatureOf<WorkloadOrchestratorConfig>(null);
        managedSelection.When(feature => feature.EnsureWritable()).Throw(new FeatureManagedException(FeatureKeys.WorkloadOrchestrator));

        var result = await CreateController(orchestratorSettingsWriter: writer, providers: managed, orchestrator: managedSelection)
            .SetReconciliationPaused(new WorkloadReconciliationPausedRequest { Paused = false }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await writer.Received(1).SetReconciliationPausedAsync(false, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_pause_does_not_enforce_consent_and_a_selection_save_enforces_it_after_the_write()
    {
        var order = new List<string>();
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        writer.SaveSelectionAsync(Arg.Any<WorkloadOrchestratorConfig>(), Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("save"); return Task.CompletedTask; });
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        enforcer.EnforceAllAsync(Arg.Any<CancellationToken>()).Returns(_ => { order.Add("enforce"); return Task.CompletedTask; });
        var controller = CreateController(consentEnforcer: enforcer, orchestratorSettingsWriter: writer);

        await controller.SetReconciliationPaused(new WorkloadReconciliationPausedRequest { Paused = true }, CancellationToken.None);
        order.Should().BeEmpty();
        await controller.SaveSelection(new WorkloadOrchestratorConfig(), CancellationToken.None);

        order.Should().Equal("save", "enforce");
    }

    [Fact]
    public async Task A_failed_enforcement_leaves_the_saved_settings_standing()
    {
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        enforcer.EnforceAllAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("db down"));

        var result = await CreateController(consentEnforcer: enforcer)
            .SaveSelection(new WorkloadOrchestratorConfig(), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_blocked_provider_switch_answers_409_provider_switch_blocked_naming_the_instance()
    {
        var blockers = new[] { new WorkloadProviderSwitchBlocker { Id = Guid.NewGuid(), GroupId = "acme.zwave", WorkloadId = "controller" } };
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        writer.SaveSelectionAsync(Arg.Any<WorkloadOrchestratorConfig>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new WorkloadSettingsBlockedException(
                KubernetesProvider.Id, ManualProvider.Id, blockers, "acme.zwave/controller still runs on it."));
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();

        var result = await CreateController(consentEnforcer: enforcer, orchestratorSettingsWriter: writer)
            .SaveSelection(new WorkloadOrchestratorConfig { Provider = ManualProvider.Id }, CancellationToken.None);

        var body = result.Result.Should().BeOfType<ConflictObjectResult>().Subject.Value.Should().BeOfType<WorkloadSettingsRefusalResponse>().Subject;
        body.Code.Should().Be("provider_switch_blocked");
        body.CurrentProvider.Should().Be(KubernetesProvider.Id);
        body.RequestedProvider.Should().Be(ManualProvider.Id);
        body.BlockingInstances.Should().ContainSingle().Which.GroupId.Should().Be("acme.zwave");
        await enforcer.DidNotReceiveWithAnyArgs().EnforceAllAsync(default);
    }

    [Fact]
    public async Task A_target_the_declared_list_does_not_hold_answers_400_provider_not_declared()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        writer.SaveSelectionAsync(Arg.Any<WorkloadOrchestratorConfig>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new WorkloadProviderNotDeclaredException(ManualProvider.Id, [KubernetesProvider.Id]));
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();

        var result = await CreateController(consentEnforcer: enforcer, orchestratorSettingsWriter: writer)
            .SaveSelection(new WorkloadOrchestratorConfig { Provider = ManualProvider.Id }, CancellationToken.None);

        var problem = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions["errorCode"].Should().Be("provider_not_declared");
        problem.Detail.Should().Contain("manual");
        await enforcer.DidNotReceiveWithAnyArgs().EnforceAllAsync(default);
    }

    [Fact]
    public async Task A_provider_in_use_answers_409_provider_in_use_listing_the_instances_and_retained_volumes()
    {
        var instance = new WorkloadProviderSwitchBlocker { Id = Guid.NewGuid(), GroupId = "acme.zwave", WorkloadId = "controller" };
        var volumeId = Guid.NewGuid();
        var block = new WorkloadSettingsBlock
        {
            Code = WorkloadSettingsBlockCodes.ProviderInUse,
            Provider = KubernetesProvider.Id,
            Reason = "Cannot relocate (namespace) the 'kubernetes' provider entry: acme.zwave/controller is bound to it.",
            Instances = [instance],
            Volumes = [new WorkloadSettingsBlockingVolume { Id = volumeId, GroupId = "acme.zwave", WorkloadId = "controller", VolumeId = "data" }],
        };
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        writer.SaveProviderEntryAsync(Arg.Any<WorkloadProviderId>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .ThrowsAsyncForAnyArgs(new WorkloadProviderInUseException([block], block.Reason));
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();

        var result = await CreateController(consentEnforcer: enforcer, orchestratorSettingsWriter: writer)
            .SaveProvider(KubernetesProvider.Id, JsonElement.Parse("""{"namespace":"elsewhere"}"""), CancellationToken.None);

        var body = result.Result.Should().BeOfType<ConflictObjectResult>().Subject.Value.Should().BeOfType<WorkloadSettingsRefusalResponse>().Subject;
        body.Code.Should().Be("provider_in_use");
        body.Message.Should().Contain("acme.zwave/controller");
        var entry = body.Entries.Should().ContainSingle().Subject;
        entry.Provider.Should().Be(KubernetesProvider.Id);
        entry.Instances.Should().ContainSingle().Which.WorkloadId.Should().Be("controller");
        entry.Volumes.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new WorkloadBlockingVolume { Id = volumeId, PluginTypeId = "acme.zwave", WorkloadId = "controller", VolumeId = "data" });
        await enforcer.DidNotReceiveWithAnyArgs().EnforceAllAsync(default);
    }

    private static IReadOnlyDictionary<WorkloadProviderId, JsonElement> Entries(string kubernetesEntry) =>
        new Dictionary<WorkloadProviderId, JsonElement> { [KubernetesProvider.Id] = JsonElement.Parse(kubernetesEntry) };

    private static Reeve.Application.Configuration.IFeatureConfig<TConfig> FeatureOf<TConfig>(TConfig? value)
        where TConfig : class
    {
        var feature = Substitute.For<Reeve.Application.Configuration.IFeatureConfig<TConfig>>();
        feature.TryGet().Returns(value);
        return feature;
    }

    private static string? PolicyOn(string methodName)
    {
        var method = typeof(WorkloadOrchestratorSettingsController).GetMethod(methodName)
            ?? throw new InvalidOperationException($"No action named {methodName}.");
        return method.GetCustomAttributes<AuthorizeAttribute>(inherit: false).Select(a => a.Policy).SingleOrDefault();
    }

    private static IWorkloadOrchestratorSettingsService Served()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.GetAsync(Arg.Any<CancellationToken>()).Returns(SampleResponse());
        return service;
    }

    private static WorkloadOrchestratorSettingsResponse SampleResponse() => new()
    {
        Settings = new WorkloadOrchestratorSettings(),
        EffectiveProvider = ManualProvider.Id,
        AutoDetected = true,
        Providers = [],
    };

    private static WorkloadOrchestratorSettingsController CreateController(
        IWorkloadOrchestratorSettingsService? service = null,
        IWorkloadSessionDiagnosticsReader? sessionDiagnosticsReader = null,
        IWorkloadSessionRegistry? sessionRegistry = null,
        Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? consentEnforcer = null,
        IWorkloadGatewaySettingsReader? gatewaySettings = null,
        Reeve.Infrastructure.Workloads.HostBootstrap.ManualGatewayProbe? manualGatewayProbe = null,
        IWorkloadOrchestratorSettingsWriter? orchestratorSettingsWriter = null,
        IWorkloadOrchestratorSettingsRules? rules = null,
        Reeve.Application.Configuration.IFeatureConfig<WorkloadProvidersConfig>? providers = null,
        Reeve.Application.Configuration.IFeatureConfig<WorkloadOrchestratorConfig>? orchestrator = null,
        Reeve.Infrastructure.Workloads.ManagedState.IWorkloadManagedStateReader? managedState = null,
        Microsoft.Extensions.Logging.ILogger<WorkloadOrchestratorSettingsController>? logger = null,
        string held = PermissionCodes.IntegrationsManage)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, ActorId.ToString()),
                    new Claim(Reeve.Contracts.AuthenticationConstants.PermissionsClaim, held),
                }, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new WorkloadOrchestratorSettingsController(
            service ?? Served(),
            sessionDiagnosticsReader ?? Substitute.For<IWorkloadSessionDiagnosticsReader>(),
            sessionRegistry ?? Substitute.For<IWorkloadSessionRegistry>(),
            consentEnforcer ?? Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>(),
            gatewaySettings ?? Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.Reader(),
            orchestratorSettingsWriter ?? Substitute.For<IWorkloadOrchestratorSettingsWriter>(),
            rules ?? MaskingNothing(),
            managedState ?? Substitute.For<Reeve.Infrastructure.Workloads.ManagedState.IWorkloadManagedStateReader>(),
            providers ?? FeatureOf<WorkloadProvidersConfig>(null),
            orchestrator ?? FeatureOf<WorkloadOrchestratorConfig>(null),
            Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.BaseUrls(),
            manualGatewayProbe ?? Reeve.Api.Tests.Workloads.GatewaySettingsDoubles.ManualProbe(
                Reeve.Infrastructure.Workloads.HostBootstrap.GatewayUpgradeOutcome.Upgraded()),
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadOrchestratorSettingsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private static IWorkloadOrchestratorSettingsRules MaskingNothing()
    {
        var rules = Substitute.For<IWorkloadOrchestratorSettingsRules>();
        rules.Mask(Arg.Any<WorkloadOrchestratorSettings>()).Returns(call => call.Arg<WorkloadOrchestratorSettings>());
        return rules;
    }
}
