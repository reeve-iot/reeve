using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    [Fact]
    public async Task A_submit_whose_flow_is_gone_disposes_the_host_services_it_built_for_a_config_flow()
    {
        var store = new InMemoryConfigFlowStore();
        var flowFactory = new TwoStepPluginFactory();
        var withoutFlows = Substitute.For<IPluginFactory>();
        withoutFlows.PluginTypeId.Returns(flowFactory.PluginTypeId);
        var resolver = Substitute.For<IInstalledPluginTypeResolver>();
        resolver.ResolveAsync(flowFactory.PluginTypeId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IPluginFactory>(flowFactory), Task.FromResult(withoutFlows));
        var built = new List<IPluginHostServices>();
        var hostServicesFactory = Substitute.For<IPluginHostServicesFactory>();
        hostServicesFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(NewDisposableHostServices(built)));
        var auditWriter = Substitute.For<IAuditWriter>();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(flowFactory), typeResolver: resolver,
            hostServicesFactory: hostServicesFactory, auditWriter: auditWriter);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, flowFactory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["name"] = "x" }, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>()
            .Which.Message.Should().Be("Plugin no longer supports config flows.");
        await auditWriter.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.configflow.crashed" && AuditMetadataReader.Reason(e) == "factory-missing"),
            Arg.Any<CancellationToken>());
        store.HasFlow(flowId).Should().BeFalse();
        built.Should().ContainSingle();
        await ((IAsyncDisposable)built[0]).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_submit_whose_flow_is_gone_disposes_the_host_services_it_built_for_an_action_flow()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(new ActionFlowPlugin());
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var built = new List<IPluginHostServices>();
        var hostServicesFactory = Substitute.For<IPluginHostServicesFactory>();
        hostServicesFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(NewDisposableHostServices(built)));
        var auditWriter = Substitute.For<IAuditWriter>();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), pluginInstanceManager: instanceManager,
            hostServicesFactory: hostServicesFactory, auditWriter: auditWriter);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1",
            new Dictionary<string, object?> { ["code"] = "1234" }, CancellationToken.None);
        instanceManager.GetPlugin(instanceId).Returns((IReevePlugin?)null);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step2",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>()
            .Which.Message.Should().Be("The plugin action is no longer available. Please try again.");
        await auditWriter.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "pluginactionflow.crashed" && AuditMetadataReader.Reason(e) == "action-flow-unavailable"),
            Arg.Any<CancellationToken>());
        store.HasFlow(flowId).Should().BeFalse();
        built.Should().HaveCount(2);
        await ((IAsyncDisposable)built[1]).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_config_submit_whose_plugin_returns_null_is_not_treated_as_a_gone_flow()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = Substitute.For<IPluginFactory, IConfigFlowFactory>();
        factory.PluginTypeId.Returns("test-null-result");
        var flowFactory = (IConfigFlowFactory)factory;
        flowFactory.StartStep.Returns(ConfigFlowStep.Form("step1", "Step 1", []));
        flowFactory.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<ConfigFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ConfigFlowResult>(null!));
        var auditWriter = Substitute.For<IAuditWriter>();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), auditWriter: auditWriter);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var submit = () => orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        await submit.Should().ThrowAsync<NullReferenceException>();
        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => AuditMetadataReader.Reason(e) == "factory-missing"), Arg.Any<CancellationToken>());
    }

    private static IPluginHostServices NewDisposableHostServices(List<IPluginHostServices> built)
    {
        var host = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        built.Add(host);
        return host;
    }
}
