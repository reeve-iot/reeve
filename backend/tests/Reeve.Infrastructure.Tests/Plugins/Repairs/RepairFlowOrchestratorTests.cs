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
    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly InMemoryAlertStore alerts = new();

    public RepairFlowOrchestratorTests()
    {
        relay.Local.Returns(new ReplicaProcess("this-replica", Guid.NewGuid()));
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

    private RepairFlowOrchestrator Build(PluginRegistry registry, Reeve.Application.Repairs.IRepairFlowSessionStore? store = null) =>
        new(new Reeve.Infrastructure.Plugins.Flows.InProcessPluginFlows(registry, instanceManager),
            services.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<RepairFlowOrchestrator>.Instance, store ?? new InMemoryRepairFlowSessionStore(clock), relay,
            new EphemeralDataProtectionProvider(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

    private static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static IRepairFlow FakeFlow(string repairFlowId, string stepId)
    {
        var flow = Substitute.For<IRepairFlow>();
        flow.RepairFlowId.Returns(repairFlowId);
        flow.StartStep.Returns(ConfigFlowStep.InfoMessage(stepId, "Fix it"));
        return flow;
    }

    private static IRepairFlowFactory FakeFactory(params IRepairFlow[] flows)
    {
        var factory = Substitute.For<IRepairFlowFactory>();
        factory.RepairFlows.Returns(flows);
        return factory;
    }

    private (Guid instanceId, Guid issueId) SeedInstanceWithOpenIssue(string pluginTypeId, string? repairFlowId)
    {
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, pluginTypeId, "Isolated Plugin", true, clock.UtcNow));
        db.SaveChanges();
        var fingerprint = PluginIssueAlerts.FingerprintOf(instanceId, "battery-lost");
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
        instanceManager.GetRepairFlowFactory(instanceId).Returns(creatingFactory);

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

        instanceManager.GetRepairFlowFactory(instanceId).Returns((IRepairFlowFactory?)null);

        var flow = FakeFlow("restart_adapter", "confirm-restart");
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        var orchestrator = Build(registry);

        var result = await orchestrator.StartAsync(Guid.NewGuid(), issueId, CancellationToken.None);

        result.FirstStep.Id.Should().Be("confirm-restart",
            "the registry-factory fallback must still resolve repair flows for non-isolated / not-currently-running instances");
    }

    [Fact]
    public async Task A_repair_flow_is_owned_by_the_process_that_started_it_and_placed_only_for_its_user()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var here = new ReplicaProcess("here", Guid.NewGuid());
        relay.Local.Returns(here);
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()));
        var userId = Guid.NewGuid();

        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        (await orchestrator.GetPlacementAsync(userId, started.FlowId, CancellationToken.None)).Owner.Should().Be(here);
        var asSomeoneElse = () => orchestrator.GetPlacementAsync(Guid.NewGuid(), started.FlowId, CancellationToken.None);
        await asSomeoneElse.Should().ThrowAsync<Reeve.Application.Repairs.RepairFlowAccessDeniedException>();
    }

    [Fact]
    public async Task A_repair_flow_tells_the_alert_it_was_started_from_to_its_own_user_only()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        relay.Local.Returns(new ReplicaProcess("here", Guid.NewGuid()));
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()));
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        (await orchestrator.GetIssueIdAsync(userId, started.FlowId, CancellationToken.None)).Should().Be(issueId);
        var asSomeoneElse = () => orchestrator.GetIssueIdAsync(Guid.NewGuid(), started.FlowId, CancellationToken.None);
        await asSomeoneElse.Should().ThrowAsync<Reeve.Application.Repairs.RepairFlowAccessDeniedException>();
        var unknown = () => orchestrator.GetIssueIdAsync(userId, "no-such-flow", CancellationToken.None);
        await unknown.Should().ThrowAsync<Reeve.Application.Repairs.RepairFlowNotFoundException>();
    }

    [Fact]
    public async Task A_repair_flow_goes_to_the_first_process_to_adopt_it_from_its_stopped_owner()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var store = new InMemoryRepairFlowSessionStore(clock);
        var userId = Guid.NewGuid();
        var gone = new ReplicaProcess("gone", Guid.NewGuid());
        var first = new ReplicaProcess("first", Guid.NewGuid());
        relay.Local.Returns(gone);
        var started = await Build(registry, store).StartAsync(userId, issueId, CancellationToken.None);

        relay.Local.Returns(first);
        (await Build(registry, store).TryAdoptAsync(started.FlowId, gone, CancellationToken.None))
            .Should().BeTrue();
        relay.Local.Returns(new ReplicaProcess("late", Guid.NewGuid()));
        var late = Build(registry, store);

        (await late.TryAdoptAsync(started.FlowId, gone, CancellationToken.None)).Should().BeFalse(
            "the flow's owner is no longer the one this process found gone");
        (await late.GetPlacementAsync(userId, started.FlowId, CancellationToken.None)).Owner.Should().Be(first);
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
        var store = new InMemoryRepairFlowSessionStore(clock);
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()), store);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        using var callerGone = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var submit = () => orchestrator.SubmitAsync(userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), callerGone.Token);

        await submit.Should().ThrowAsync<OperationCanceledException>("a caller that gave up is not a plugin that crashed");
        (await store.GetAsync(started.FlowId, CancellationToken.None)).Should().NotBeNull();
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
        instanceManager.GetRepairFlowFactory(instanceId).Returns(creatingFactory);
        var store = new InMemoryRepairFlowSessionStore(clock);
        var orchestrator = Build(EmptyRegistry(), store);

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
        instanceManager.GetRepairFlowFactory(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var store = new InMemoryRepairFlowSessionStore(clock);
        var orchestrator = Build(EmptyRegistry(), store);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "first",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Error>();
        (await store.GetAsync(started.FlowId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_repair_flow_that_moves_to_a_client_value_step_logs_a_warning_naming_the_flow()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var flow = FakeFlow("fix", "first");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns((ConfigFlowResult)new ConfigFlowResult.NextStep(ConfigFlowStep.ClientValue("cv", "Value", "test.kind")));
        var creatingFactory = FakeFactory(flow);
        instanceManager.GetRepairFlowFactory(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var logger = Substitute.For<ILogger<RepairFlowOrchestrator>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var orchestrator = new RepairFlowOrchestrator(
            new Reeve.Infrastructure.Plugins.Flows.InProcessPluginFlows(EmptyRegistry(), instanceManager),
            services.GetRequiredService<IServiceScopeFactory>(), clock, logger, new InMemoryRepairFlowSessionStore(clock), relay,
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
        instanceManager.GetRepairFlowFactory(instanceId).Returns((IRepairFlowFactory?)null);

        var hostServices = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        var hostServicesFactory = services.GetRequiredService<IRepairFlowHostServicesFactory>();
        hostServicesFactory.CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var store = new InMemoryRepairFlowSessionStore(clock);
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()), store);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(
            userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Retry>();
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
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()));
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Done>();
        (await alerts.FindAsync(issueId))!.State.Should().Be(AlertState.Resolved);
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
        instanceManager.GetRepairFlowFactory(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var store = new InMemoryRepairFlowSessionStore(clock);
        var orchestrator = Build(EmptyRegistry(), store);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        await orchestrator.SubmitAsync(userId, started.FlowId, "enter",
            new Dictionary<string, object?> { ["code"] = secret, ["note"] = "visible-note" }, CancellationToken.None);

        var stored = await store.GetAsync(started.FlowId, CancellationToken.None);
        var storedJson = System.Text.Json.JsonSerializer.Serialize(stored, Reeve.Contracts.Serialization.JsonSerializerOptionsDefaults.CanonicalWire);
        storedJson.Should().NotContain(secret, "a secret answer must not sit in Redis in plaintext");
        storedJson.Should().Contain("visible-note", "only the declared secret fields are protected");

        var finish = await orchestrator.SubmitAsync(userId, started.FlowId, "confirm",
            new Dictionary<string, object?>(), CancellationToken.None);

        finish.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Done>();
        seenPrior!["enter"]["code"].Should().Be(secret, "the plugin gets the answer it was given, not the stored envelope");
        seenPrior["enter"]["note"].Should().Be("visible-note");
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
        instanceManager.GetRepairFlowFactory(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var store = new InMemoryRepairFlowSessionStore(clock);
        var orchestrator = Build(EmptyRegistry(), store);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "not-the-current-step",
            new Dictionary<string, object?> { ["code"] = secret }, CancellationToken.None);

        result.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Error>();
        await flow.DidNotReceiveWithAnyArgs().SubmitAsync(default!, default!, default!, default);
        var stored = await store.GetAsync(started.FlowId, CancellationToken.None);
        stored.Should().NotBeNull("a stale submit does not end the flow");
        System.Text.Json.JsonSerializer.Serialize(stored, Reeve.Contracts.Serialization.JsonSerializerOptionsDefaults.CanonicalWire)
            .Should().NotContain(secret);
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
    public async Task A_repair_step_whose_session_a_peer_adopted_meanwhile_writes_nothing_and_says_the_owner_is_lost()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var store = new InMemoryRepairFlowSessionStore(clock);
        var peer = new ReplicaProcess("peer", Guid.NewGuid());
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        string? flowId = null;
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await store.ChangeOwnerAsync(flowId!, relay.Local, peer, CancellationToken.None);
                return (ConfigFlowResult)new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("after", "After"));
            });
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()), store);
        var userId = Guid.NewGuid();
        flowId = (await orchestrator.StartAsync(userId, issueId, CancellationToken.None)).FlowId;

        var submit = () => orchestrator.SubmitAsync(userId, flowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        await submit.Should().ThrowAsync<FlowOwnerLostException>();
        var stored = await store.GetAsync(flowId, CancellationToken.None);
        stored!.Owner.Should().Be(peer);
        stored.CurrentStepId.Should().Be("confirm-restart", "the peer continues from the step it adopted");
    }
    [Theory]
    [InlineData("error")]
    [InlineData("finish")]
    [InlineData("throws")]
    [InlineData("client-value")]
    [InlineData("unrecognised")]
    public async Task A_stale_owners_step_that_ends_the_session_does_not_end_one_a_peer_adopted(string ending)
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var store = new InMemoryRepairFlowSessionStore(clock);
        var peer = new ReplicaProcess("peer", Guid.NewGuid());
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        string? flowId = null;
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await store.ChangeOwnerAsync(flowId!, relay.Local, peer, CancellationToken.None);
                return ending switch
                {
                    "error" => (ConfigFlowResult)new ConfigFlowResult.Error("still broken from here"),
                    "finish" => new ConfigFlowResult.Finish(new Dictionary<string, object?>()),
                    "client-value" => new ConfigFlowResult.NextStep(ConfigFlowStep.ClientValue("scan", "Scan", "test.kind")),
                    "unrecognised" => Reeve.Infrastructure.Tests.Plugins.ConfigFlow.ConfigFlowOrchestratorTests.UnrecognisedFlowResult(),
                    _ => throw new InvalidOperationException("boom"),
                };
            });
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IPluginHostServices>());
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()), store);
        var userId = Guid.NewGuid();
        flowId = (await orchestrator.StartAsync(userId, issueId, CancellationToken.None)).FlowId;

        var submit = () => orchestrator.SubmitAsync(userId, flowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        await submit.Should().ThrowAsync<FlowOwnerLostException>();
        var stored = await store.GetAsync(flowId, CancellationToken.None);
        stored.Should().NotBeNull("the stale owner's end must not remove the adopter's session");
        stored!.Owner.Should().Be(peer);
        (await alerts.FindAsync(issueId))!.State.Should().NotBe(AlertState.Resolved, "a refused finish repairs nothing");
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("poll")]
    public async Task A_stale_owners_retry_or_poll_is_refused_and_leaves_the_peers_session(string outcome)
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var store = new InMemoryRepairFlowSessionStore(clock);
        var peer = new ReplicaProcess("peer", Guid.NewGuid());
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        string? flowId = null;
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await store.ChangeOwnerAsync(flowId!, relay.Local, peer, CancellationToken.None);
                return outcome == "retry" ? (ConfigFlowResult)new ConfigFlowResult.Retry("again") : new ConfigFlowResult.Poll("confirm-restart", 1000);
            });
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IPluginHostServices>());
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()), store);
        var userId = Guid.NewGuid();
        flowId = (await orchestrator.StartAsync(userId, issueId, CancellationToken.None)).FlowId;

        var submit = () => orchestrator.SubmitAsync(userId, flowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        await submit.Should().ThrowAsync<FlowOwnerLostException>();
        (await store.GetAsync(flowId, CancellationToken.None))!.Owner.Should().Be(peer);
    }

    [Fact]
    public async Task The_owners_step_that_ends_the_session_removes_it()
    {
        var (_, issueId) = SeedInstanceWithOpenIssue("factory-plugin", "restart_adapter");
        var store = new InMemoryRepairFlowSessionStore(clock);
        var flow = FakeFlow("restart_adapter", "confirm-restart");
        flow.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns((ConfigFlowResult)new ConfigFlowResult.Error("still broken"));
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<IPluginHostServices>());
        var factory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        ((IRepairFlowFactory)factory).RepairFlows.Returns(new[] { flow });
        var orchestrator = Build(new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["factory-plugin"] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()), store);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "confirm-restart", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Error>();
        (await store.GetAsync(started.FlowId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_submit_whose_flow_is_gone_disposes_the_host_services_it_built()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var creatingFactory = FakeFactory(FakeFlow("fix", "first"));
        instanceManager.GetRepairFlowFactory(instanceId).Returns(creatingFactory);
        var hostServices = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var store = new InMemoryRepairFlowSessionStore(clock);
        var orchestrator = Build(EmptyRegistry(), store);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        instanceManager.GetRepairFlowFactory(instanceId).Returns((IRepairFlowFactory?)null);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "first",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Error>()
            .Which.Message.Should().Be("Plugin no longer supports repair flows.");
        (await store.GetAsync(started.FlowId, CancellationToken.None)).Should().BeNull();
        await ((IAsyncDisposable)hostServices).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_submit_whose_flow_id_is_no_longer_published_ends_with_the_unregistered_message_and_disposes_the_host_services()
    {
        var (instanceId, issueId) = SeedInstanceWithOpenIssue("isolated-plugin", "fix");
        var publishing = FakeFactory(FakeFlow("fix", "first"));
        instanceManager.GetRepairFlowFactory(instanceId).Returns(publishing);
        var hostServices = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(hostServices);
        var store = new InMemoryRepairFlowSessionStore(clock);
        var orchestrator = Build(EmptyRegistry(), store);
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);
        var republished = FakeFactory(FakeFlow("other", "first"));
        instanceManager.GetRepairFlowFactory(instanceId).Returns(republished);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "first",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Error>()
            .Which.Message.Should().Be("Repair flow is no longer registered.");
        (await store.GetAsync(started.FlowId, CancellationToken.None)).Should().BeNull();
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
        instanceManager.GetRepairFlowFactory(instanceId).Returns(creating);
        var plainHostServices = Substitute.For<IPluginHostServices>();
        services.GetRequiredService<IRepairFlowHostServicesFactory>()
            .CreateAsync(instanceId, Arg.Any<CancellationToken>()).Returns(plainHostServices);
        var orchestrator = Build(EmptyRegistry());
        var userId = Guid.NewGuid();
        var started = await orchestrator.StartAsync(userId, issueId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(userId, started.FlowId, "first",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<Reeve.Application.Repairs.RepairFlowSubmitResult.Error>()
            .Which.Message.Should().Be("Unsupported result type.");
    }
}
