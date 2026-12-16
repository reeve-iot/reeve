using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Reeve.Domain.Entities;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class TriggerSyncRunnerTests : IAsyncLifetime
{
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly TriggerPluginRegistry _triggerRegistry = new([], []);
    private readonly IWorkflowEngine _workflowEngine = Substitute.For<IWorkflowEngine>();
    private readonly ILogger<TriggerSyncRunner> _logger = Substitute.For<ILogger<TriggerSyncRunner>>();
    private readonly AutomationTriggerReloader _reloader = TestTriggerSync.Reloader();
    private TriggerRunDispatcher _dispatcher = null!;

    public async ValueTask InitializeAsync() => _dispatcher = await TestTriggerRunDispatcher.StartedAsync();

    public ValueTask DisposeAsync() => new ValueTask(_dispatcher.StopAndDisposeAsync());

    public TriggerSyncRunnerTests()
    {
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        _scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);

        var dbContext = TestDbContextFactory.Create(Guid.NewGuid().ToString());
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(dbContext);

        _scopeFactory.ClearReceivedCalls();
    }

    [Fact]
    public async Task Leader_arms_a_webhook_with_the_decrypted_secret()
    {
        var db = TestDbContextFactory.Create(nameof(Leader_arms_a_webhook_with_the_decrypted_secret));
        var owner = Guid.NewGuid();
        db.SeedUser(owner);
        var now = DateTimeOffset.UtcNow;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, owner, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, owner, now);
        db.Automations.Add(automation);
        var receivedSecret = (string?)null;
        var plugin = Substitute.For<ITriggerPlugin>();
        _ = plugin.StartAsync(Arg.Any<TriggerContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("Webhook");
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, false, true, null, null)]);
        factory.Create(Arg.Do<IReadOnlyDictionary<string, string>>(config => receivedSecret = config["secret"]))
            .Returns(plugin);
        var registry = new TriggerPluginRegistry([factory], []);
        var provider = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        var scopedProtector = new TriggerConfigProtector(provider, registry, NullLogger<TriggerConfigProtector>.Instance, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "Webhook",
            scopedProtector.ProtectNew("Webhook", """{"webhookId":"leader-hook","secret":"leader-secret"}"""), true, now));
        await db.SaveChangesAsync();

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var services = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(services);
        services.GetService(typeof(ReeveDbContext)).Returns(db);
        services.GetService(typeof(TriggerConfigProtector)).Returns(scopedProtector);
        var runner = new TriggerSyncRunner(scopeFactory, registry, _workflowEngine, TestTriggerSync.Reloader(),
            new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(),
            TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        receivedSecret.Should().Be("leader-secret");
    }

    [Fact]
    public async Task RunCycleAsync_ShouldSync_WhenNotInSafeMode()
    {
        var runner = new TriggerSyncRunner(
            _scopeFactory, _triggerRegistry, _workflowEngine, _reloader,
            new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(_scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(_scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        _scopeFactory.Received().CreateScope();
    }

    [Fact]
    public async Task RunCycleAsync_ShouldNotSync_WhenInSafeMode()
    {
        var runner = new TriggerSyncRunner(
            _scopeFactory, _triggerRegistry, _workflowEngine, _reloader,
            new SafeModeState(true, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(_scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(_scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        _scopeFactory.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task RunCycleAsync_ShouldDrainTypeRestarts_BeforeSync()
    {
        _reloader.RequestTypeRestartHere("acme.trigger");
        _reloader.RequestTypeRestartHere("other.trigger");

        var runner = new TriggerSyncRunner(
            _scopeFactory, _triggerRegistry, _workflowEngine, _reloader,
            new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(_scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(_scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        _reloader.DrainTypeRestarts(_ => true).Should().BeEmpty(
            "RunCycleAsync must drain the type-restart set each cycle");
    }

    [Fact]
    public async Task ParseTriggerConfiguration_ShouldNormalizeNonStringValues()
    {
        const string json = "{\"offsetMinutes\":30,\"enabled\":true,\"label\":\"test\"}";

        var result = TriggerSyncRunner.ParseTriggerConfiguration(json);

        result["offsetMinutes"].Should().Be("30");
        result["enabled"].Should().Be("true");
        result["label"].Should().Be("test");
    }

    [Fact]
    public async Task RunCycleAsync_ShouldNotThrow_WhenScopeCreationSucceeds()
    {
        var runner = new TriggerSyncRunner(
            _scopeFactory, _triggerRegistry, _workflowEngine, _reloader,
            new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(_scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(_scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        var act = async () => await runner.RunCycleAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RunCycleAsync_WithIncludeLeaderOwnedFalse_StartsOnlyFeedDrivenTriggers()
    {
        var db = TestDbContextFactory.Create(nameof(RunCycleAsync_WithIncludeLeaderOwnedFalse_StartsOnlyFeedDrivenTriggers));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Test Auto", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var stateChangeTriggerId = Guid.NewGuid();
        var cronTriggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(stateChangeTriggerId, automation.Id, "StateChange", "{}", true, now));
        db.AutomationTriggers.Add(new AutomationTrigger(cronTriggerId, automation.Id, "Cron", "{}", true, now));
        await db.SaveChangesAsync();

        var startedTypes = new List<string>();

        ITriggerPlugin MakePlugin() =>
            NSubstitute.Substitute.For<ITriggerPlugin>();

        var stateChangeFactory = NSubstitute.Substitute.For<ITriggerPluginFactory>();
        stateChangeFactory.TriggerTypeId.Returns("StateChange");
        stateChangeFactory.Create(Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(_ => { startedTypes.Add("StateChange"); return MakePlugin(); });

        var cronFactory = NSubstitute.Substitute.For<ITriggerPluginFactory>();
        cronFactory.TriggerTypeId.Returns("Cron");
        cronFactory.Create(Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(_ => { startedTypes.Add("Cron"); return MakePlugin(); });

        var registry = new TriggerPluginRegistry([stateChangeFactory, cronFactory], []);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

        var runner = new TriggerSyncRunner(
            scopeFactory, registry, _workflowEngine, TestTriggerSync.Reloader(),
            new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None, TriggerLoop.EveryReplica);

        startedTypes.Should().Contain("StateChange",
            "feed-driven triggers must start on every replica");
        startedTypes.Should().NotContain("Cron",
            "leader-owned Cron triggers must not start on non-owner replicas");
    }

    [Fact]
    public async Task RunCycleAsync_WarnsOnceWhenATriggerReferencesADeviceThatNoLongerExists()
    {
        var db = TestDbContextFactory.Create(nameof(RunCycleAsync_WarnsOnceWhenATriggerReferencesADeviceThatNoLongerExists));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Enable lampki", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var missingDeviceId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automation.Id, "DeviceEvent",
            $$"""{"deviceId":"{{missingDeviceId}}","eventType":"button.singleClick","buttonIndex":0}""",
            true, now));
        await db.SaveChangesAsync();

        var deviceEventFactory = Substitute.For<ITriggerPluginFactory>();
        deviceEventFactory.TriggerTypeId.Returns("DeviceEvent");
        deviceEventFactory.Create(Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(_ => Substitute.For<ITriggerPlugin>());

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

        var logger = new CapturingLogger<TriggerSyncRunner>();
        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([deviceEventFactory], []), _workflowEngine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null), logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        var warnings = logger.Warnings;
        warnings.Should().ContainSingle("the dead reference must be named exactly once")
            .Which.Should().Contain(missingDeviceId.ToString()).And.Contain(triggerId.ToString());

        await runner.RunCycleAsync(CancellationToken.None);
        logger.Warnings.Should().HaveCount(1,
            "a standing dangling reference must not re-warn every sync cycle");
    }

    [Fact]
    public async Task A_fire_payload_reaches_the_workflow_engine()
    {
        var db = TestDbContextFactory.Create(nameof(A_fire_payload_reaches_the_workflow_engine));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Driveway", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "DeviceEvent", "{}", true, now));
        await db.SaveChangesAsync();

        TriggerContext? captured = null;
        var plugin = Substitute.For<ITriggerPlugin>();
        _ = plugin.StartAsync(Arg.Do<TriggerContext>(c => captured = c), Arg.Any<CancellationToken>());

        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

        IReadOnlyDictionary<string, object?>? forwarded = null;
        _ = _workflowEngine.ExecuteAsync(
            Arg.Any<Guid>(), Arg.Do<ReeveWorkflow.Abstractions.WorkflowFire?>(f => forwarded = f?.Payload),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([factory], []), _workflowEngine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);
        captured.Should().NotBeNull("the runner must have armed the trigger");

        await captured!.FireAsync(
            "event:cam|obs:1",
            new Dictionary<string, object?> { ["zone"] = "driveway", ["objectClass"] = "person" },
            CancellationToken.None);
        await _dispatcher.RunsFinishedAsync();

        await _workflowEngine.Received(1).ExecuteAsync(
            workflow.Id,
            Arg.Is<ReeveWorkflow.Abstractions.WorkflowFire?>(f => f != null && f.AutomationId == automation.Id
                && f.TriggerId == triggerId
                && f.DedupKey == null),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        forwarded.Should().NotBeNull("the fire payload must reach the engine");
        forwarded!["zone"].Should().Be("driveway");
        forwarded["objectClass"].Should().Be("person");
    }

    [Fact]
    public async Task A_keyless_fire_reaches_the_engine_with_no_payload()
    {
        var db = TestDbContextFactory.Create(nameof(A_keyless_fire_reaches_the_engine_with_no_payload));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Nightly", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "DeviceEvent", "{}", true, now));
        await db.SaveChangesAsync();

        TriggerContext? captured = null;
        var plugin = Substitute.For<ITriggerPlugin>();
        _ = plugin.StartAsync(Arg.Do<TriggerContext>(c => captured = c), Arg.Any<CancellationToken>());

        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([factory], []), _workflowEngine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);
        await captured!.FireAsync(null, null, CancellationToken.None);
        await _dispatcher.RunsFinishedAsync();

        await _workflowEngine.Received(1).ExecuteAsync(
            workflow.Id,
            Arg.Is<ReeveWorkflow.Abstractions.WorkflowFire?>(f => f != null && f.AutomationId == automation.Id
                && f.TriggerId == triggerId && f.DedupKey == null && f.Payload.Count == 0),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_oversized_payload_key_is_dropped_and_the_run_still_starts()
    {
        var db = TestDbContextFactory.Create(nameof(An_oversized_payload_key_is_dropped_and_the_run_still_starts));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Driveway", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "DeviceEvent", "{}", true, now));
        await db.SaveChangesAsync();

        TriggerContext? captured = null;
        var plugin = Substitute.For<ITriggerPlugin>();
        plugin.StartAsync(Arg.Do<TriggerContext>(c => captured = c), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

        var engine = Substitute.For<IWorkflowEngine>();
        var logger = new CapturingLogger<TriggerSyncRunner>();
        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([factory], []), engine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null), logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        await captured!.FireAsync(null, new Dictionary<string, object?>
        {
            ["zone"] = "driveway",
            ["blob"] = new string('x', 4096),
        }, CancellationToken.None);
        await _dispatcher.RunsFinishedAsync();

        await engine.Received(1).ExecuteAsync(
            workflow.Id,
            Arg.Is<ReeveWorkflow.Abstractions.WorkflowFire?>(f => f != null && f.AutomationId == automation.Id && f.TriggerId == triggerId
                && f.Payload.Count == 1 && (string?)f.Payload["zone"] == "driveway"),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        logger.Warnings.Should().ContainSingle()
            .Which.Should().Contain(triggerId.ToString(), "the operator has to know WHICH trigger did it")
            .And.Contain("blob (too large)", "the bound is internal, so this line is the author's only feedback")
            .And.NotContain("xxxxxxxxxx", "the warning names the key, never the value — a value can be a plate");
    }

    [Fact]
    public async Task A_dropped_payload_key_is_noted_in_the_history_of_the_run_that_went_without_it()
    {
        var db = TestDbContextFactory.Create(nameof(A_dropped_payload_key_is_noted_in_the_history_of_the_run_that_went_without_it));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Driveway", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "DeviceEvent", "{}", true, now));
        await db.SaveChangesAsync();
        var executionLogId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(
            executionLogId, automation.Id, workflow.Id, workflow.CurrentVersionId!.Value, triggerId,
            WorkflowExecutionStatus.Succeeded, now, 1));
        await db.WorkflowStore().SaveChangesAsync();

        TriggerContext? captured = null;
        var plugin = Substitute.For<ITriggerPlugin>();
        plugin.StartAsync(Arg.Do<TriggerContext>(c => captured = c), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);
        serviceProvider.GetService(typeof(ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext)).Returns(db.WorkflowStore());

        var engine = Substitute.For<IWorkflowEngine>();
        engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WorkflowSubRunOutcomeScope.Take()?.Report(parked: false, executionLogId);
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });
        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([factory], []), engine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null), new CapturingLogger<TriggerSyncRunner>(),
            _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
        await runner.RunCycleAsync(CancellationToken.None);

        var cycle = new SelfReferencing();
        cycle.Self = cycle;
        await captured!.FireAsync(null, new Dictionary<string, object?>
        {
            ["zone"] = "driveway",
            ["cycle"] = cycle,
        }, CancellationToken.None);
        await _dispatcher.RunsFinishedAsync();

        db.ChangeTracker.Clear();
        var note = db.WorkflowStore().WorkflowExecutionLogEntries
            .Where(entry => entry.ExecutionLogId == executionLogId).ToList()
            .Should().ContainSingle("the run went without one key, and its history says so once").Subject;
        note.Level.Should().Be(LogEntryLevel.Warning);
        note.Message.Should().Contain("cycle (not serialisable)").And.Contain("must serialise to JSON")
            .And.NotContain("driveway", "the note names the key and the rule, never a value");
    }

    [Fact]
    public async Task A_dropped_payload_key_is_noted_in_the_history_of_a_parked_run_the_fire_woke()
    {
        var db = TestDbContextFactory.Create(nameof(A_dropped_payload_key_is_noted_in_the_history_of_a_parked_run_the_fire_woke));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Driveway", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "DeviceEvent", "{}", true, now));
        await db.SaveChangesAsync();
        var parkedRunId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(
            parkedRunId, automation.Id, workflow.Id, workflow.CurrentVersionId!.Value, triggerId,
            WorkflowExecutionStatus.Running, now, 1));
        await db.WorkflowStore().SaveChangesAsync();

        TriggerContext? captured = null;
        var plugin = Substitute.For<ITriggerPlugin>();
        plugin.StartAsync(Arg.Do<TriggerContext>(c => captured = c), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);
        serviceProvider.GetService(typeof(ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext)).Returns(db.WorkflowStore());

        var wakeSource = TestWakeSource.Over(new WorkflowParkedWait(
            Guid.NewGuid(), parkedRunId, WorkflowSuspensionKind.WaitForTrigger,
            new HashSet<string>(StringComparer.Ordinal) { WorkflowDependencyKeys.TriggerIdPrefix + triggerId }, now));
        var wakes = new List<WorkflowSuspensionWake>();
        using var waker = wakeSource.Subscribe((wake, _) =>
        {
            lock (wakes) wakes.Add(wake);
            return Task.CompletedTask;
        });
        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([factory], []), Substitute.For<IWorkflowEngine>(),
            TestTriggerSync.Reloader(), new SafeModeState(false, null), new CapturingLogger<TriggerSyncRunner>(),
            _dispatcher, wakeSource, TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
        await runner.RunCycleAsync(CancellationToken.None);

        var cycle = new SelfReferencing();
        cycle.Self = cycle;
        await captured!.FireAsync(null, new Dictionary<string, object?>
        {
            ["zone"] = "driveway",
            ["cycle"] = cycle,
        }, CancellationToken.None);
        await _dispatcher.RunsFinishedAsync();

        wakes.Should().ContainSingle("the parked run was handed this fire");
        db.ChangeTracker.Clear();
        var note = db.WorkflowStore().WorkflowExecutionLogEntries
            .Where(entry => entry.ExecutionLogId == parkedRunId).ToList()
            .Should().ContainSingle("the woken run's wait went without one key, and its history says so once").Subject;
        note.Level.Should().Be(LogEntryLevel.Warning);
        note.Message.Should().Contain("cycle (not serialisable)").And.Contain("must serialise to JSON")
            .And.NotContain("driveway", "the note names the key and the rule, never a value");
    }

    [Fact]
    public async Task A_payload_the_bound_kept_whole_leaves_no_note()
    {
        var db = TestDbContextFactory.Create(nameof(A_payload_the_bound_kept_whole_leaves_no_note));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Driveway", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "DeviceEvent", "{}", true, now));
        await db.SaveChangesAsync();

        TriggerContext? captured = null;
        var plugin = Substitute.For<ITriggerPlugin>();
        plugin.StartAsync(Arg.Do<TriggerContext>(c => captured = c), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

        var engine = Substitute.For<IWorkflowEngine>();
        engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WorkflowSubRunOutcomeScope.Take()?.Report(parked: false, Guid.NewGuid());
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });
        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([factory], []), engine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null), new CapturingLogger<TriggerSyncRunner>(),
            _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
        await runner.RunCycleAsync(CancellationToken.None);

        await captured!.FireAsync(null, new Dictionary<string, object?> { ["zone"] = "driveway" }, CancellationToken.None);
        await _dispatcher.RunsFinishedAsync();

        await engine.Received(1).ExecuteAsync(
            workflow.Id, Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        serviceProvider.DidNotReceive().GetService(typeof(ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext));
    }

    private sealed class SelfReferencing
    {
        public SelfReferencing? Self { get; set; }
    }

    [Fact]
    public void The_trigger_data_json_carries_the_payload_and_survives_a_quote()
    {
        var triggerId = Guid.NewGuid();
        var firedAt = new DateTimeOffset(2026, 8, 24, 23, 14, 5, TimeSpan.Zero);

        var json = TriggerSyncRunner.BuildTriggerDataEnvelope(
            triggerId,
            new Dictionary<string, object?>
            {
                ["zone"] = """the "front" gate""",
                ["objectClass"] = "person",
            },
            firedAt,
            maxValueBytes: 1024).ToJsonString();

        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        parsed.RootElement.GetProperty("zone").GetString().Should().Be("""the "front" gate""");
        parsed.RootElement.GetProperty("objectClass").GetString().Should().Be("person");
        parsed.RootElement.GetProperty("triggerId").GetString().Should().Be(triggerId.ToString(),
            "a workflow already reading triggerId off the port must keep working");
        parsed.RootElement.GetProperty("id").GetString().Should().Be(triggerId.ToString());
        parsed.RootElement.GetProperty("firedAt").GetString().Should().Be(firedAt.ToString("O"));
    }

    [Fact]
    public void The_trigger_data_json_of_a_payloadless_fire_carries_only_the_host_members()
    {
        var json = TriggerSyncRunner.BuildTriggerDataEnvelope(
            Guid.NewGuid(), payload: null, DateTimeOffset.UnixEpoch, maxValueBytes: 1024).ToJsonString();

        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        parsed.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(new[] { "triggerId", "id", "firedAt" });
    }

    [Fact]
    public async Task The_port_masks_a_secret_looking_key_and_the_trigger_namespace_does_not()
    {
        var triggerId = Guid.NewGuid();
        var payload = new Dictionary<string, object?> { ["token"] = "s3cr3t", ["zone"] = "driveway" };

        var json = TriggerSyncRunner.BuildTriggerDataEnvelope(
            triggerId, payload, DateTimeOffset.UnixEpoch, maxValueBytes: 1024).ToJsonString();

        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        parsed.RootElement.GetProperty("token").GetString().Should().Be("***");
        parsed.RootElement.GetProperty("zone").GetString().Should().Be("driveway");
        json.Should().NotContain("s3cr3t");

        var resolver = await Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.Trigger.ResolverFactory(
            new ReeveWorkflow.Core.Expressions.ExpressionNamespaceScope(
                new ServiceCollection().BuildServiceProvider(), null, triggerId,
                new TriggerEnvelope(DateTimeOffset.UnixEpoch, payload)), CancellationToken.None);

        ((System.Text.Json.JsonElement)resolver.Resolve(["token"]).Value!).GetString().Should().Be("s3cr3t",
            "an expression compares the value the plugin sent; masking it there would silently break a "
            + "condition rather than protect anything a person reads");
    }

    [Fact]
    public void A_value_the_serialiser_refuses_degrades_to_a_marker_and_keeps_the_rest()
    {
        var triggerId = Guid.NewGuid();
        var firedAt = new DateTimeOffset(2026, 8, 24, 23, 14, 5, TimeSpan.Zero);

        var json = TriggerSyncRunner.BuildTriggerDataEnvelope(
            triggerId,
            new Dictionary<string, object?>
            {
                ["confidence"] = double.NaN,
                ["box"] = default(System.Text.Json.JsonElement),
                ["zone"] = "driveway",
            },
            firedAt,
            maxValueBytes: 1024).ToJsonString();

        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        parsed.RootElement.GetProperty("confidence").GetString().Should().Be("[unserializable]",
            "a non-finite double is refused per-value, not per-payload");
        parsed.RootElement.GetProperty("box").GetString().Should().Be("[unserializable]");
        parsed.RootElement.GetProperty("zone").GetString().Should().Be("driveway",
            "one unusable value must not cost a sibling the run can read");
        parsed.RootElement.GetProperty("triggerId").GetString().Should().Be(triggerId.ToString());
        parsed.RootElement.GetProperty("id").GetString().Should().Be(triggerId.ToString());
        parsed.RootElement.GetProperty("firedAt").GetString().Should().Be(firedAt.ToString("O"));
    }

    [Fact]
    public async Task StartTriggerAsync_HandsThePluginItsOwnTriggerRowId()
    {
        var db = TestDbContextFactory.Create(nameof(StartTriggerAsync_HandsThePluginItsOwnTriggerRowId));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Gate", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var triggerId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Switch", "Test switch", null,
            new DeviceSource(Guid.NewGuid(), "test-switch", "Switch", null, now), now));

        db.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automation.Id, "DeviceEvent",
            $$"""{"deviceId":"{{deviceId}}","__triggerId":"{{Guid.NewGuid()}}"}""",
            true, now));
        await db.SaveChangesAsync();

        IReadOnlyDictionary<string, string>? handed = null;
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(call =>
            {
                handed = call.Arg<IReadOnlyDictionary<string, string>>();
                return Substitute.For<ITriggerPlugin>();
            });

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([factory], []), _workflowEngine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        handed.Should().NotBeNull("the trigger must have been armed");
        handed!.Should().ContainKey(TriggerSyncRunner.ReservedTriggerIdKey);
        handed[TriggerSyncRunner.ReservedTriggerIdKey].Should().Be(triggerId.ToString(),
            "the value must be THIS trigger's row id and not the one the operator stored");
        handed.Should().ContainKey("deviceId", "injecting the reserved key must not disturb the operator's fields");

        handed.Keys.Where(k => k.StartsWith("__", StringComparison.Ordinal))
            .Should().BeSubsetOf(TriggerSyncRunner.HostReservedTriggerConfigKeys,
                "a key the host injects but never strips silently overwrites whatever the operator stored there");
    }

    [Fact]
    public async Task StartTriggerAsync_LeavesOwnerIdAsTheAuthorsUserId()
    {
        var db = TestDbContextFactory.Create(nameof(StartTriggerAsync_LeavesOwnerIdAsTheAuthorsUserId));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test WF", null, "{}", null, null, true, userId, now);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Gate", null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "DeviceEvent", "{}", true, now));
        await db.SaveChangesAsync();

        TriggerContext? started = null;
        var plugin = Substitute.For<ITriggerPlugin>();
        plugin.StartAsync(Arg.Any<TriggerContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                started = call.Arg<TriggerContext>();
                return Task.CompletedTask;
            });

        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(db);

        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([factory], []), _workflowEngine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null), _logger, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        started.Should().NotBeNull();
        started!.OwnerId.Should().Be(userId, "OwnerId is the automation author, and nothing else");
        started.OwnerId.Should().NotBe(triggerId);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }
}
