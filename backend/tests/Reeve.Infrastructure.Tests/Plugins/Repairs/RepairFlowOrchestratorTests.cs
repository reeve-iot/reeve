using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Repairs;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Xunit;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

public sealed class RepairFlowOrchestratorTests : IAsyncDisposable
{
    private readonly ServiceProvider services;
    private readonly ReeveDbContext db;
    private readonly TestClock clock = new(new DateTimeOffset(2026, 7, 11, 12, 0, 0, TimeSpan.Zero));
    private readonly IPluginInstanceManager instanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly InMemoryAlertStore alerts = new();

    public RepairFlowOrchestratorTests()
    {
        var collection = new ServiceCollection();
        var dbRoot = new InMemoryDatabaseRoot();
        var dbName = $"repair-orch-{Guid.NewGuid():N}";
        collection.AddDbContext<ReeveDbContext>(o => o.UseInMemoryDatabase(dbName, dbRoot));
        collection.AddSingleton(Substitute.For<IRepairFlowHostServicesFactory>());
        collection.AddSingleton(Substitute.For<Reeve.Application.Auditing.IAuditWriter>());
        collection.AddSingleton<IAlertRegistry>(alerts);
        collection.AddSingleton<IAlertLookup>(alerts);
        services = collection.BuildServiceProvider();
        db = services.GetRequiredService<ReeveDbContext>();
        db.Database.EnsureCreated();
    }

    public async ValueTask DisposeAsync()
    {
        await db.DisposeAsync();
        await services.DisposeAsync();
    }

    private RepairFlowOrchestrator Build(PluginRegistry registry, InMemoryDialogs? dialogs = null, Reeve.Infrastructure.Plugins.Flows.IPluginFlows? pluginFlows = null) =>
        new(pluginFlows ?? new Reeve.Tests.Shared.DirectPluginFlows(registry, instanceManager),
            services.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<RepairFlowOrchestrator>.Instance, dialogs ?? new InMemoryDialogs(),
            new EphemeralDataProtectionProvider(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

    private static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));

    private static IRepairFlow FakeFlow(string repairFlowId, string stepId)
    {
        var flow = Substitute.For<IRepairFlow>();
        flow.RepairFlowId.Returns(repairFlowId);
        flow.StartStep.Returns(ConfigFlowStep.InfoMessage(stepId, "Fix it"));
        return flow;
    }

    private static IReevePlugin FakeFactory(params IRepairFlow[] flows)
    {
        var factory = Substitute.For<IReevePlugin, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(flows);
        return factory;
    }

    private RepairFlowOrchestrator BuildSubmitting(string repairFlowId, Func<RepairFlowContext, Task<ConfigFlowResult>> submit)
    {
        var flow = FakeFlow(repairFlowId, "confirm-restart");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(call => submit(call.Arg<RepairFlowContext>()));
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IPluginHostServices>());
        return Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([])));
    }

    private IReadOnlyList<Reeve.Application.Auditing.AuditEntry> ClearedEntries() =>
        services.GetRequiredService<Reeve.Application.Auditing.IAuditWriter>().ReceivedCalls()
            .Select(call => (Reeve.Application.Auditing.AuditEntry)call.GetArguments()[0]!)
            .Where(entry => entry.Action == "repairs.issue.cleared")
            .ToArray();

    private (Guid instanceId, Guid issueId) SeedInstanceWithOpenIssue(string pluginTypeId, string? repairFlowId, string? subject = null)
    {
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, pluginTypeId, "Isolated Plugin", true, clock.UtcNow));
        db.SaveChanges();
        var fingerprint = PluginIssueAlerts.FingerprintOf(instanceId, "battery-lost", subject);
        alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, Reeve.Domain.Entities.IssueSeverity.Warning,
            new AlertPayload("Battery reading was lost.", null, repairFlowId, null, null), clock.UtcNow)).GetAwaiter().GetResult();
        return (instanceId, alerts.FindAsync(fingerprint.Hash).GetAwaiter().GetResult()!.Id);
    }

    [Fact]
    public async Task StartAsync_resolves_repair_flow_from_creating_factory_when_registry_factory_publishes_none()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "reinterview_node");

        var flow = FakeFlow("reinterview_node", "confirm-reinterview");
        var creatingFactory = FakeFactory(flow);
        instanceManager.GetPlugin(instanceId).Returns(creatingFactory);

        var orchestrator = Build(EmptyRegistry());

        var result = await orchestrator.StartAsync(Guid.NewGuid(), issueId, CancellationToken.None);

        result.FirstStep.Id.Should().Be("confirm-reinterview",
            "the orchestrator must resolve the flow from the factory that created the running instance even when " +
            "the registry factory publishes no repair flows (the assembly-isolated-plugin case)");
    }

    [Fact]
    public async Task StartAsync_falls_back_to_registry_factory_when_instance_creating_factory_has_none()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");

        instanceManager.GetPlugin(instanceId).Returns((IReevePlugin?)null);

        var flow = FakeFlow("restart_adapter", "confirm-restart");
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]));

        var orchestrator = Build(registry);

        var result = await orchestrator.StartAsync(Guid.NewGuid(), issueId, CancellationToken.None);

        result.FirstStep.Id.Should().Be("confirm-restart",
            "the registry-factory fallback must still resolve repair flows for non-isolated / not-currently-running instances");
    }

    [Fact]
    public async Task A_repair_flow_tells_the_alert_it_was_started_from_to_its_own_user_only()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([])));
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        (await orchestrator.GetIssueIdAsync(userId, started.FlowId, CancellationToken.None)).Should().Be(issueId);
        var asSomeoneElse = () => orchestrator.GetIssueIdAsync(Guid.NewGuid(), started.FlowId, CancellationToken.None);
        await asSomeoneElse.Should().ThrowAsync<RepairFlowAccessDeniedException>();
        var unknown = () => orchestrator.GetIssueIdAsync(userId, "no-such-flow", CancellationToken.None);
        await unknown.Should().ThrowAsync<RepairFlowNotFoundException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repair_submit_its_caller_abandons_keeps_the_session_for_the_next_submit(bool pluginThrowsItsOwnException)
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                }
                catch (OperationCanceledException) when (pluginThrowsItsOwnException)
                {
                    throw new InvalidOperationException("the connection was closed");
                }
                return (ConfigFlowResult)new ConfigFlowResult.Finish(new Dictionary<string, object?>());
            });
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([])), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        using var callerGone = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var submit = () => orchestrator.SubmitAsync(userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), callerGone.Token);

        await submit.Should().ThrowAsync<OperationCanceledException>("a caller that gave up is not a plugin that crashed");
        dialogs.StateOf(started.FlowId).Should().NotBeNull();
    }

    [Fact]
    public async Task A_repair_flow_that_opens_on_a_client_value_step_is_refused_at_start()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var flow = Substitute.For<IRepairFlow>();
        flow.RepairFlowId.Returns("fix");
        var clientValueStep = ConfigFlowStep.ClientValue("cv", "Value", "test.kind");
        flow.StartStep.Returns(clientValueStep);
        var creatingFactory = FakeFactory(flow);
        instanceManager.GetPlugin(instanceId).Returns(creatingFactory);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(EmptyRegistry(), dialogs);

        var start = () => orchestrator.StartAsync(Guid.NewGuid(), issueId, CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_repair_flow_that_moves_to_a_client_value_step_ends_with_an_error_and_keeps_no_session()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var flow = FakeFlow("fix", "first");
        var clientValueNext = new ConfigFlowResult.NextStep(ConfigFlowStep.ClientValue("cv", "Value", "test.kind"));
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns((ConfigFlowResult)clientValueNext);
        var creatingFactory = FakeFactory(flow);
        instanceManager.GetPlugin(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(EmptyRegistry(), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "first",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<RepairFlowSubmitResult.Error>();
        dialogs.StateOf(started.FlowId).Should().BeNull();
    }

    [Fact]
    public async Task A_repair_flow_that_moves_to_a_client_value_step_logs_a_warning_naming_the_flow()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var flow = FakeFlow("fix", "first");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns((ConfigFlowResult)new ConfigFlowResult.NextStep(ConfigFlowStep.ClientValue("cv", "Value", "test.kind")));
        var creatingFactory = FakeFactory(flow);
        instanceManager.GetPlugin(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var logger = Substitute.For<ILogger<RepairFlowOrchestrator>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var orchestrator = new RepairFlowOrchestrator(
            new Reeve.Tests.Shared.DirectPluginFlows(EmptyRegistry(), instanceManager),
            services.GetRequiredService<IServiceScopeFactory>(), clock, logger, new InMemoryDialogs(),
            new EphemeralDataProtectionProvider(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        await orchestrator.SubmitAsync(userId, started.FlowId, "first", new Dictionary<string, object?>(), CancellationToken.None);

        var warning = logger.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(ILogger.Log)
            && (LogLevel)c.GetArguments()[0]! == LogLevel.Warning);
        warning.GetArguments()[2]!.ToString().Should().Contain("fix").And.Contain("isolated-plugin");
    }

    [Fact]
    public async Task SubmitAsync_disposes_host_services_after_the_plugin_returns()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns((ConfigFlowResult)new ConfigFlowResult.Retry("Try again"));
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        instanceManager.GetPlugin(instanceId).Returns((IReevePlugin?)null);

        var hostServices = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        var hostServicesFactory = services.GetRequiredService<IRepairFlowHostServicesFactory>();
        hostServicesFactory.CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([])), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(
            userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<RepairFlowSubmitResult.Retry>();
        await ((IAsyncDisposable)hostServices).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_flow_that_finishes_resolves_the_alert_it_was_repairing()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns((ConfigFlowResult)new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IPluginHostServices>());
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([])));
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<RepairFlowSubmitResult.Done>();
        (await alerts.FindAsync(issueId))!.State.Should().Be(AlertState.Resolved);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("adapter-1")]
    public async Task A_finished_repair_logs_the_issue_it_cleared_once_as_the_user(string? subject)
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter", subject);
        var orchestrator = BuildSubmitting("restart_adapter", _ => Task.FromResult<ConfigFlowResult>(
            new ConfigFlowResult.Finish(new Dictionary<string, object?>())));
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        await orchestrator.SubmitAsync(userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        var entry = ClearedEntries().Should().ContainSingle().Subject;
        entry.ActorUserId.Should().Be(userId);
        entry.EntityType.Should().Be("PluginIssue");
        entry.EntityId.Should().Be(issueId);
        var expected = new Dictionary<string, object?>
        {
            ["pluginInstanceId"] = instanceId,
            ["code"] = "battery-lost",
            ["severity"] = "Warning",
            ["initiatedBy"] = userId.ToString(),
        };
        if (subject is not null) expected["subject"] = subject;
        entry.Metadata.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task A_finished_repair_adds_no_second_entry_for_an_issue_the_plugin_cleared()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var registry = new PluginIssueRegistry(instanceId, services.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<RepairFlowOrchestrator>.Instance);
        var orchestrator = BuildSubmitting("restart_adapter", async _ =>
        {
            await registry.ClearIssueAsync("battery-lost");
            return new ConfigFlowResult.Finish(new Dictionary<string, object?>());
        });
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        await orchestrator.SubmitAsync(userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        ClearedEntries().Should().ContainSingle().Which.ActorUserId.Should().BeNull();
    }

    [Fact]
    public async Task A_repair_flow_that_does_not_finish_logs_no_cleared_issue()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var orchestrator = BuildSubmitting("restart_adapter", _ => Task.FromResult<ConfigFlowResult>(
            new ConfigFlowResult.Error("still broken")));
        var userId = Guid.NewGuid();
        var failing = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        await orchestrator.SubmitAsync(userId, failing.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);
        var aborted = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        await orchestrator.AbortAsync(userId, aborted.FlowId, CancellationToken.None);

        ClearedEntries().Should().BeEmpty();
        (await alerts.FindAsync(issueId))!.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_repair_flow_keeps_a_secret_answer_out_of_the_stored_session_and_still_hands_it_to_the_plugin()
    {
        const string secret = "sharing-code-8472-1190";
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var secretField = new PluginConfigField("code", "Code", PluginConfigFieldType.Text, true, true, null, null);
        var plainField = new PluginConfigField("note", "Note", PluginConfigFieldType.Text, false, false, null, null);
        var flow = Substitute.For<IRepairFlow>();
        flow.RepairFlowId.Returns("fix");
        flow.StartStep.Returns(ConfigFlowStep.Form("enter", "Enter", [secretField, plainField]));
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? seenPrior = null;
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (call.ArgAt<string>(0) == "enter")
                    return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("confirm", "Confirm")));
                seenPrior = call.ArgAt<RepairFlowContext>(2).PriorStepAnswers;
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
            });
        var creatingFactory = FakeFactory(flow);
        instanceManager.GetPlugin(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(EmptyRegistry(), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        await orchestrator.SubmitAsync(userId, started.FlowId, "enter",
            new Dictionary<string, object?> { ["code"] = secret, ["note"] = "visible-note" }, CancellationToken.None);

        var storedJson = dialogs.StateOf(started.FlowId);
        storedJson.Should().NotContain(secret, "the dialog's state is held on another replica in plain text");
        storedJson.Should().Contain("visible-note", "only the declared secret fields are protected");

        var finish = await orchestrator.SubmitAsync(userId, started.FlowId, "confirm",
            new Dictionary<string, object?>(), CancellationToken.None);

        finish.Should().BeOfType<RepairFlowSubmitResult.Done>();
        seenPrior!["enter"]["code"].Should().Be(secret, "the plugin gets the answer it was given, not the stored envelope");
        seenPrior["enter"]["note"]!.ToString().Should().Be("visible-note");
    }

    [Fact]
    public async Task A_secret_answer_to_a_later_step_is_kept_out_of_the_stored_session_and_still_handed_to_the_plugin()
    {
        const string secret = "sharing-code-8472-1190";
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var secretField = new PluginConfigField("code", "Code", PluginConfigFieldType.Text, true, true, null, null);
        var flow = FakeFlow("fix", "intro");
        object? seenCode = null;
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                switch (call.ArgAt<string>(0))
                {
                    case "intro":
                        return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.Form("enter", "Enter", [secretField])));
                    case "enter":
                        return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("confirm", "Confirm")));
                    default:
                        seenCode = call.ArgAt<RepairFlowContext>(2).PriorStepAnswers["enter"]["code"];
                        return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
                }
            });
        var creatingFactory = FakeFactory(flow);
        instanceManager.GetPlugin(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(EmptyRegistry(), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        await SubmitAsync(orchestrator, userId, started.FlowId, "intro");

        await orchestrator.SubmitAsync(userId, started.FlowId, "enter",
            new Dictionary<string, object?> { ["code"] = secret }, CancellationToken.None);

        dialogs.StateOf(started.FlowId).Should().NotContain(secret);
        await SubmitAsync(orchestrator, userId, started.FlowId, "confirm");
        seenCode.Should().Be(secret);
    }

    [Fact]
    public async Task A_repair_submit_for_a_step_other_than_the_current_one_is_refused_and_stores_nothing()
    {
        const string secret = "sharing-code-8472-1190";
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var secretField = new PluginConfigField("code", "Code", PluginConfigFieldType.Text, true, true, null, null);
        var flow = Substitute.For<IRepairFlow>();
        flow.RepairFlowId.Returns("fix");
        flow.StartStep.Returns(ConfigFlowStep.Form("enter", "Enter", [secretField]));
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("confirm", "Confirm"))));
        var creatingFactory = FakeFactory(flow);
        instanceManager.GetPlugin(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(EmptyRegistry(), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "not-the-current-step",
            new Dictionary<string, object?> { ["code"] = secret }, CancellationToken.None);

        result.Should().BeOfType<RepairFlowSubmitResult.Error>();
        await flow.DidNotReceiveWithAnyArgs().SubmitAsync(default!, default!, default!, default);
        dialogs.StateOf(started.FlowId).Should().NotBeNull("a stale submit does not end the flow").And.NotContain(secret);
    }

    [Fact]
    public async Task A_flow_cannot_be_started_for_an_alert_that_is_resolved_or_has_no_flow()
    {
        var (_, resolvedId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var (_, noFlowId) = SeedInstanceWithOpenIssue("factory-plugin", null);
        await alerts.ClearAsync((await alerts.FindAsync(resolvedId))!.Fingerprint, clock.UtcNow);
        var orchestrator = Build(EmptyRegistry());

        var resolved = () => orchestrator.StartAsync(Guid.NewGuid(), resolvedId, CancellationToken.None);
        var noFlow = () => orchestrator.StartAsync(Guid.NewGuid(), noFlowId, CancellationToken.None);
        var unknown = () => orchestrator.StartAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);

        await resolved.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no longer open*");
        await noFlow.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no repair flow*");
        await unknown.Should().ThrowAsync<ArgumentException>();
    }
    [Fact]
    public async Task A_step_that_ends_the_flow_removes_its_dialog()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var dialogs = new InMemoryDialogs();
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns((ConfigFlowResult)new ConfigFlowResult.Error("still broken"));
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IPluginHostServices>());
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([])), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<RepairFlowSubmitResult.Error>();
        dialogs.StateOf(started.FlowId).Should().BeNull();
    }

    [Fact]
    public async Task A_submit_whose_flow_is_gone_disposes_the_host_services_it_built()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var creatingFactory = FakeFactory(FakeFlow("fix", "first"));
        instanceManager.GetPlugin(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(EmptyRegistry(), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        instanceManager.GetPlugin(instanceId).Returns((IReevePlugin?)null);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "first",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<RepairFlowSubmitResult.Error>()
            .Which.Message.Should().Be("Plugin no longer supports repair flows.");
        dialogs.StateOf(started.FlowId).Should().BeNull();
        await ((IAsyncDisposable)hostServices).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_submit_whose_flow_id_is_no_longer_published_ends_with_the_unregistered_message_and_disposes_the_host_services()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var publishing = FakeFactory(FakeFlow("fix", "first"));
        instanceManager.GetPlugin(instanceId).Returns(publishing);
        var hostServices = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(EmptyRegistry(), dialogs);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        var republished = FakeFactory(FakeFlow("other", "first"));
        instanceManager.GetPlugin(instanceId).Returns(republished);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "first",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<RepairFlowSubmitResult.Error>()
            .Which.Message.Should().Be("Repair flow is no longer registered.");
        dialogs.StateOf(started.FlowId).Should().BeNull();
        await ((IAsyncDisposable)hostServices).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_submit_whose_plugin_returns_null_takes_the_unsupported_result_path()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var flow = FakeFlow("fix", "first");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ConfigFlowResult>(null!));
        var creating = FakeFactory(flow);
        instanceManager.GetPlugin(instanceId).Returns(creating);
        var plainHostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(plainHostServices);
        var orchestrator = Build(EmptyRegistry());
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "first",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<RepairFlowSubmitResult.Error>()
            .Which.Message.Should().Be("Unsupported result type.");
    }

    private (Guid UserId, Guid IssueId, PluginRegistry Registry) FlowAnswering(Func<Task<ConfigFlowResult>> answer)
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => answer());
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IPluginHostServices>());
        return (Guid.NewGuid(), issueId, new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([])));
    }

    private static Task<RepairFlowSubmitResult> SubmitAsync(RepairFlowOrchestrator orchestrator, Guid userId, string flowId, string stepId) =>
        orchestrator.SubmitAsync(userId, flowId, stepId, new Dictionary<string, object?>(), CancellationToken.None);

    [Fact]
    public async Task A_flow_started_on_one_replica_goes_on_and_finishes_on_another()
    {
        var answers = new Queue<ConfigFlowResult>([
            new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("after", "After")),
            new ConfigFlowResult.Finish(new Dictionary<string, object?>()),
        ]);
        var (userId, issueId, registry) = FlowAnswering(() => Task.FromResult(answers.Dequeue()));
        var dialogs = new InMemoryDialogs();
        var first = Build(registry, dialogs);
        var second = Build(registry, dialogs);
        var started = await first.StartAsync(userId, issueId, CancellationToken.None);

        (await SubmitAsync(second, userId, started.FlowId, "confirm-restart")).Should().BeOfType<RepairFlowSubmitResult.NextStep>();
        (await SubmitAsync(first, userId, started.FlowId, "after")).Should().BeOfType<RepairFlowSubmitResult.Done>();

        (await alerts.FindAsync(issueId))!.State.Should().Be(AlertState.Resolved);
        dialogs.StateOf(started.FlowId).Should().BeNull();
    }

    [Fact]
    public async Task A_second_click_while_the_step_runs_is_refused_and_the_first_one_goes_on()
    {
        var answer = new TaskCompletionSource<ConfigFlowResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (userId, issueId, registry) = FlowAnswering(() => answer.Task);
        var orchestrator = Build(registry);
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        var first = SubmitAsync(orchestrator, userId, started.FlowId, "confirm-restart");

        var second = () => SubmitAsync(orchestrator, userId, started.FlowId, "confirm-restart");

        await second.Should().ThrowAsync<RepairFlowBusyException>();
        answer.SetResult(new ConfigFlowResult.Retry("again"));
        (await first).Should().BeOfType<RepairFlowSubmitResult.Retry>();
        (await second()).Should().BeOfType<RepairFlowSubmitResult.Retry>("a finished step lets the next one in");
    }

    [Theory]
    [InlineData("next")]
    [InlineData("finish")]
    [InlineData("error")]
    public async Task A_step_whose_flow_was_aborted_meanwhile_finds_it_gone_and_repairs_nothing(string outcome)
    {
        var answer = new TaskCompletionSource<ConfigFlowResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (userId, issueId, registry) = FlowAnswering(() => answer.Task);
        var dialogs = new InMemoryDialogs();
        var orchestrator = Build(registry, dialogs);
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        var running = SubmitAsync(orchestrator, userId, started.FlowId, "confirm-restart");
        await orchestrator.AbortAsync(userId, started.FlowId, CancellationToken.None);

        answer.SetResult(outcome switch
        {
            "next" => new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("after", "After")),
            "finish" => new ConfigFlowResult.Finish(new Dictionary<string, object?>()),
            _ => new ConfigFlowResult.Error("still broken"),
        });

        await ((Func<Task>)(() => running)).Should().ThrowAsync<RepairFlowNotFoundException>();
        dialogs.StateOf(started.FlowId).Should().BeNull();
        (await alerts.FindAsync(issueId))!.State.Should().Be(AlertState.Open);
    }
}
