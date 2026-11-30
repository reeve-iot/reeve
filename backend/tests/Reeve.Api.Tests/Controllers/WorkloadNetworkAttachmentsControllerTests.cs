using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Docker.DotNet;
using AwesomeAssertions;
using k8s;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Core.Network;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadNetworkAttachmentsControllerTests
{
    [Fact]
    public void Controller_requires_integrations_manage()
    {
        typeof(WorkloadNetworkAttachmentsController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .Should().ContainSingle().Which.Should().Be(PermissionCodes.IntegrationsManage);
    }

    [Fact]
    public void No_controller_action_relaxes_the_gate_with_allow_anonymous()
    {
        typeof(WorkloadNetworkAttachmentsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData(WorkloadNetworkAttachmentUnavailableReasons.MultusNotInstalled)]
    [InlineData(WorkloadNetworkAttachmentUnavailableReasons.Forbidden)]
    [InlineData(WorkloadNetworkAttachmentUnavailableReasons.ProviderUnavailable)]
    [InlineData(WorkloadNetworkAttachmentUnavailableReasons.NoneInNamespace)]
    [InlineData(WorkloadNetworkAttachmentUnavailableReasons.NotSupported)]
    public async Task Every_degraded_case_returns_200_with_an_empty_list_and_its_exact_reason(string reason)
    {
        var harness = new Harness();

        if (reason == WorkloadNetworkAttachmentUnavailableReasons.NotSupported)
        {
            harness.UseProvider(ManualProvider.Id);
        }
        else
        {
            harness.UseProvider(KubernetesProvider.Id);
            harness.KubernetesSource.Degrades(reason);
        }

        var body = await harness.GetAsync();

        body.Items.Should().BeEmpty();
        body.UnavailableReason.Should().Be(reason);
        body.Provider.Should().Be(
            reason == WorkloadNetworkAttachmentUnavailableReasons.NotSupported
                ? ManualProvider.Id
                : KubernetesProvider.Id);
    }

    [Fact]
    public async Task A_populated_kubernetes_enumeration_lists_every_item_by_name_only_and_no_unavailable_reason()
    {
        var harness = new Harness();
        harness.UseProvider(KubernetesProvider.Id);
        harness.KubernetesSource.Returns(
            new WorkloadNetworkAttachmentDto { Name = "iot-macvlan" },
            new WorkloadNetworkAttachmentDto { Name = "opaque-nad" });

        var body = await harness.GetAsync();

        body.Provider.Should().Be(KubernetesProvider.Id);
        body.UnavailableReason.Should().BeNull();
        body.Items.Select(item => item.Name).Should().Equal("iot-macvlan", "opaque-nad");

        var items = JsonNode.Parse(JsonSerializer.Serialize(body))!["items"]!.AsArray();
        items.Select(i => i!.AsObject().Select(p => p.Key)).Should().NotBeEmpty().And.AllSatisfy(keys => keys.Should().Equal("name"));
    }

    [Fact]
    public async Task The_manual_provider_calls_neither_source_and_reports_not_supported()
    {
        var harness = new Harness();
        harness.UseProvider(ManualProvider.Id);
        harness.ArmEverySourceToFailTheTest();

        var body = await harness.GetAsync();

        body.Provider.Should().Be(ManualProvider.Id);
        body.Items.Should().BeEmpty();
        body.UnavailableReason.Should().Be(WorkloadNetworkAttachmentUnavailableReasons.NotSupported);

        harness.KubernetesSource.Calls.Should().Be(0);
        harness.DockerSource.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Each_provider_dispatches_to_exactly_one_source()
    {
        var kubernetes = new Harness();
        kubernetes.UseProvider(KubernetesProvider.Id);
        kubernetes.KubernetesSource.Returns(
            new WorkloadNetworkAttachmentDto { Name = "iot-macvlan" });
        kubernetes.DockerSource.Throws =
            new InvalidOperationException("the docker source must not be reached on kubernetes");

        await kubernetes.GetAsync();
        kubernetes.KubernetesSource.Calls.Should().Be(1);
        kubernetes.DockerSource.Calls.Should().Be(0);

        var docker = new Harness();
        docker.UseProvider(DockerProvider.Id);
        docker.DockerSource.Returns();
        docker.KubernetesSource.Throws =
            new InvalidOperationException("the kubernetes source must not be reached on docker");

        await docker.GetAsync();
        docker.DockerSource.Calls.Should().Be(1);
        docker.KubernetesSource.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_rather_than_degrading()
    {
        var harness = new Harness();
        harness.UseProvider(KubernetesProvider.Id);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        harness.KubernetesSource.Throws = new OperationCanceledException(cts.Token);

        var act = async () => await harness.Controller.List(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void The_response_contract_pins_its_json_property_names()
    {
        var response = new WorkloadNetworkAttachmentListResponse
        {
            Provider = KubernetesProvider.Id,
            Items =
            [
                new WorkloadNetworkAttachmentDto { Name = "iot-macvlan" },
            ],
            UnavailableReason = WorkloadNetworkAttachmentUnavailableReasons.NoneInNamespace,
        };

        var root = JsonNode.Parse(JsonSerializer.Serialize(response))!.AsObject();

        root.Select(p => p.Key).Should().BeEquivalentTo("provider", "items", "unavailableReason");
        root["provider"]!.GetValue<string>().Should().Be("kubernetes");
        root["unavailableReason"]!.GetValue<string>().Should().Be("none-in-namespace");

        var item = root["items"]!.AsArray()[0]!.AsObject();
        item.Select(p => p.Key).Should().BeEquivalentTo("name");

        var again = JsonSerializer.Deserialize<WorkloadNetworkAttachmentListResponse>(
            JsonSerializer.Serialize(response))!;
        again.Provider.Should().Be(KubernetesProvider.Id);
        again.UnavailableReason.Should().Be("none-in-namespace");
        again.Items.Should().ContainSingle().Which.Should().BeEquivalentTo(response.Items[0]);
    }

    private sealed class Harness
    {
        public IWorkloadOrchestratorSettingsService SettingsService { get; } =
            Substitute.For<IWorkloadOrchestratorSettingsService>();

        public FakeNetworkAttachmentSource KubernetesSource { get; } = new(KubernetesProvider.Id);

        public FakeNetworkAttachmentSource DockerSource { get; } = new(DockerProvider.Id);

        public WorkloadNetworkAttachmentsController Controller { get; }

        public Harness()
        {
            UseProvider(ManualProvider.Id);

            var service = new NetworkAttachmentEnumerationService(
                SettingsService, [KubernetesSource, DockerSource]);

            Controller = new WorkloadNetworkAttachmentsController(service)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
        }

        public void UseProvider(WorkloadProviderId provider, string? @namespace = "reeve-workloads")
        {
            var settings = new WorkloadOrchestratorSettings { Provider = provider }
                .WithProvider(KubernetesProvider.Id, new KubernetesProviderSettings { Namespace = @namespace })
                .WithProvider(DockerProvider.Id, new DockerProviderSettings { SocketUri = "unix:///var/run/docker.sock" });

            SettingsService.GetAsync(Arg.Any<CancellationToken>()).Returns(
                new WorkloadOrchestratorSettingsResponse
                {
                    Settings = settings,
                    EffectiveProvider = provider,
                    AutoDetected = false,
                    Providers = [],
                });
        }

        public void ArmEverySourceToFailTheTest()
        {
            KubernetesSource.Throws = new InvalidOperationException("the kubernetes source must not be asked");
            DockerSource.Throws = new InvalidOperationException("the docker source must not be asked");
        }

        public async Task<WorkloadNetworkAttachmentListResponse> GetAsync()
        {
            var result = await Controller.List(CancellationToken.None);
            var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
            ok.StatusCode.Should().Be(StatusCodes.Status200OK);
            return ok.Value.Should().BeOfType<WorkloadNetworkAttachmentListResponse>().Subject;
        }
    }
}
