using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Observability;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests;

public sealed class WebhookTriggerTests : IDisposable
{
    private readonly Guid _ownerId = Guid.NewGuid();
    private readonly DbContextOptions<ReeveDbContext> _dbOptions;
    private readonly ReeveDbContext _dbContext;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WebhookTriggerService> _logger;
    private readonly IHostApplicationLifetime _appLifetime;
    private readonly IWorkflowEngine _workflowEngine;
    private readonly IServiceProvider _serviceProvider;
    private readonly CancellationTokenSource _appStoppingCts = new();
    private readonly WebhookTriggerService _sut;
    private readonly SiblingCondition _sibling = new();
    private readonly List<TriggerRunDispatcher> _dispatchers = [];
    private TriggerRunDispatcher _dispatcher = null!;

    public WebhookTriggerTests()
    {
        _dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _dbContext = new ReeveDbContext(_dbOptions);

        _workflowEngine = Substitute.For<IWorkflowEngine>();

        _serviceProvider = Substitute.For<IServiceProvider>();
        _serviceProvider.GetService(typeof(ReeveDbContext)).Returns(_ => new ReeveDbContext(_dbOptions));
        _serviceProvider.GetService(typeof(IWorkflowEngine)).Returns(_workflowEngine);
        _serviceProvider.GetService(typeof(IWorkflowEnabledGate)).Returns(TestWorkflowEnabledGate.AllEnabled);

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(_serviceProvider);

        _scopeFactory = Substitute.For<IServiceScopeFactory>();
        _scopeFactory.CreateScope().Returns(scope);

        _logger = Substitute.For<ILogger<WebhookTriggerService>>();

        _appLifetime = Substitute.For<IHostApplicationLifetime>();
        _appLifetime.ApplicationStopping.Returns(_appStoppingCts.Token);

        _sut = new WebhookTriggerService(_logger, _scopeFactory, _appLifetime);
        UseTriggerLane(TestWakeSource.Over(), NullLogger<TriggerSyncRunner>.Instance);
    }

    private void UseTriggerLane(ReeveWorkflowWakeSource wakeSource, ILogger<TriggerSyncRunner> runnerLogger)
    {
        _dispatcher = new TriggerRunDispatcher(
            Options.Create(new TriggerRunOptions()), Reeve.Infrastructure.Tests.Automations.TestDomainMetrics.Create(), NullLogger<TriggerRunDispatcher>.Instance);
        _dispatcher.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        _dispatchers.Add(_dispatcher);
        var runner = new TriggerSyncRunner(
            _scopeFactory,
            new TriggerPluginRegistry([], []),
            _workflowEngine,
            TestTriggerSync.Reloader(),
            new Reeve.Application.Bootstrap.SafeModeState(false, null),
            runnerLogger,
            _dispatcher,
            wakeSource,
            new AutomationTriggerMatchGate(
                _scopeFactory, new TriggerStateConditionRegistry([_sibling]), TestTriggerSync.NoRemovedDevices,
                TestTriggerSync.EveryDeviceVisible, NullLogger<AutomationTriggerMatchGate>.Instance),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
            PermissivePluginGenerationGuard.Instance, TestTriggerSync.FixedSource(), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
        _serviceProvider.GetService(typeof(TriggerSyncRunner)).Returns(runner);
    }

    private async Task<Guid> SeedSiblingAsync(Guid automationId)
    {
        var siblingId = Guid.NewGuid();
        _dbContext.AutomationTriggers.Add(new AutomationTrigger(
            siblingId, automationId, _sibling.TriggerTypeId, "{}", isEnabled: true, DateTimeOffset.UtcNow));
        await _dbContext.SaveChangesAsync();
        return siblingId;
    }

    [Theory]
    [InlineData(AutomationTriggerMatchMode.All, false, false)]
    [InlineData(AutomationTriggerMatchMode.All, true, true)]
    [InlineData(AutomationTriggerMatchMode.Any, false, true)]
    public async Task TriggerWebhookAsync_OnNonLeaderReplica_RunsOnlyWhenTheMatchGateAdmitsIt(
        AutomationTriggerMatchMode matchMode, bool siblingHolds, bool runs)
    {
        var webhookId = "gated-webhook-" + Guid.NewGuid();
        var (workflowId, automationId, triggerId) = await SeedWebhookTriggerAsync(webhookId, matchMode: matchMode);
        await SeedSiblingAsync(automationId);
        _sibling.Holds = siblingHolds;
        StubEngineRun(workflowId, automationId, triggerId);

        var invocationId = await _sut.TriggerWebhookAsync(webhookId, null, "{}", null, "127.0.0.1");

        invocationId.Should().NotBeNull("the call itself is accepted; whether the automation runs is the gate's decision");
        await Spin.UntilAsync(() => _sut.BackgroundRunsForTests == 0, because: "the webhook's background hand-off never ended");
        await _dispatcher.RunsFinishedAsync();
        await _workflowEngine.Received(runs ? 1 : 0).ExecuteAsync(
            workflowId, Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    private async Task<(Guid WorkflowId, Guid AutomationId, Guid TriggerId)> SeedWebhookTriggerAsync(
        string webhookId, string? secret = null, AutomationTriggerMatchMode matchMode = AutomationTriggerMatchMode.Any)
    {
        var workflowId = Guid.NewGuid();
        var automationId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var configJson = secret is null
            ? $$"""{"webhookId":"{{webhookId}}"}"""
            : $$"""{"webhookId":"{{webhookId}}","secret":"{{secret}}"}""";

        _dbContext.WorkflowStore().Workflows.Add(SeededWorkflow.New(
            workflowId, "wf", null, "{}", null, null, isEnabled: true, Guid.NewGuid(), now));
        _dbContext.Automations.Add(new Automation(
            automationId, "auto", null, workflowId, inputParametersJson: null,
            isEnabled: true, isDebugMode: false, Guid.NewGuid(), now, folderId: null, triggerMatchMode: matchMode));
        _dbContext.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automationId, "Webhook", configJson, isEnabled: true, now));
        await _dbContext.SaveBothAsync();

        return (workflowId, automationId, triggerId);
    }

    private void StubEngineRun(Guid workflowId, Guid automationId, Guid triggerId) =>
        _workflowEngine
            .ExecuteAsync(workflowId, Arg.Is<ReeveWorkflow.Abstractions.WorkflowFire?>(f => f != null && f.AutomationId == automationId && f.TriggerId == triggerId),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>()));

    [Fact]
    public async Task TriggerWebhookAsync_WhenWebhookRegistered_DispatchesCallbackAndLogsAccepted()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        var fired = false;
        var firedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _sut.RegisterWebhook(webhookId, _ownerId, null, ct =>
        {
            fired = true;
            firedSignal.TrySetResult();
            return Task.CompletedTask;
        });

        var invocationId = await _sut.TriggerWebhookAsync(webhookId, null, """{"key":"value"}""", null, "127.0.0.1");

        invocationId.Should().NotBeNull();

        var invocations = await _dbContext.WebhookInvocations
            .Where(i => i.WebhookId == webhookId)
            .ToListAsync();
        invocations.Should().HaveCount(1);
        invocations[0].Id.Should().Be(invocationId!.Value);
        invocations[0].StatusCode.Should().Be(202);
        invocations[0].SourceIp.Should().Be("127.0.0.1");
        invocations[0].BodyJson.Should().Be("""{"key":"value"}""");

        (await Task.WhenAny(firedSignal.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(firedSignal.Task);
        fired.Should().BeTrue();
    }

    [Fact]
    public async Task TriggerWebhookAsync_RunsWorkflowInBackground_DoesNotBlockOnTheCallback()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _sut.RegisterWebhook(webhookId, _ownerId, null, async ct =>
        {
            callbackStarted.TrySetResult();
            await gate.Task;
        });

        var triggerTask = _sut.TriggerWebhookAsync(webhookId, null, null, null, "127.0.0.1");

        var finished = await Task.WhenAny(triggerTask, Task.Delay(TimeSpan.FromSeconds(5)));
        finished.Should().BeSameAs(triggerTask, "the webhook must not block the HTTP response on the workflow run");

        var invocationId = await triggerTask;
        invocationId.Should().NotBeNull();

        (await Task.WhenAny(callbackStarted.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(callbackStarted.Task);

        gate.SetResult();
    }

    [Fact]
    public async Task TriggerWebhookAsync_RunsCallbackWithAppLifetimeToken_NotTheRequestToken()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        CancellationToken capturedToken = default;
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _sut.RegisterWebhook(webhookId, _ownerId, null, ct =>
        {
            capturedToken = ct;
            captured.TrySetResult();
            return Task.CompletedTask;
        });

        using var requestCts = new CancellationTokenSource();
        var invocationId = await _sut.TriggerWebhookAsync(webhookId, null, null, null, "127.0.0.1", requestCts.Token);
        invocationId.Should().NotBeNull();

        (await Task.WhenAny(captured.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(captured.Task);

        requestCts.Cancel();
        capturedToken.IsCancellationRequested.Should().BeFalse("a client disconnect must not cancel the workflow");

        capturedToken.Should().Be(_appStoppingCts.Token);
        _appStoppingCts.Cancel();
        capturedToken.IsCancellationRequested.Should().BeTrue("the background run cancels cooperatively on app shutdown");
    }

    [Fact]
    public async Task TriggerWebhookAsync_WithInvalidSecret_ReturnsNullAndStoresNothing()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        var fired = false;

        _sut.RegisterWebhook(webhookId, _ownerId, "correct-secret", ct =>
        {
            fired = true;
            return Task.CompletedTask;
        });

        var result = await _sut.TriggerWebhookAsync(webhookId, "wrong-secret", """{"filler":"x"}""",
            new Dictionary<string, string> { ["Cookie"] = "session=1" }, "203.0.113.9");

        result.Should().BeNull();
        fired.Should().BeFalse();
        (await _dbContext.WebhookInvocations.AnyAsync(i => i.WebhookId == webhookId))
            .Should().BeFalse("a caller without the secret must not be able to write into the database");

        var accepted = await _sut.TriggerWebhookAsync(webhookId, "correct-secret", """{"filler":"x"}""", null, "203.0.113.9");
        accepted.Should().NotBeNull();
        (await _dbContext.WebhookInvocations.CountAsync(i => i.WebhookId == webhookId)).Should().Be(1);
    }

    [Fact]
    public async Task TriggerWebhookAsync_WhenNotRegistered_ReturnsNull()
    {
        var result = await _sut.TriggerWebhookAsync("non-existent-webhook", null, null, null, null);

        result.Should().BeNull();
    }

    [Fact]
    public async Task TriggerWebhookAsync_OnNonLeaderReplica_ResolvesFromDbAndEnqueuesWorkflow()
    {
        var webhookId = "shared-webhook-" + Guid.NewGuid();
        var (workflowId, automationId, triggerId) = await SeedWebhookTriggerAsync(webhookId);

        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workflowEngine
            .ExecuteAsync(workflowId, Arg.Is<ReeveWorkflow.Abstractions.WorkflowFire?>(f => f != null && f.AutomationId == automationId && f.TriggerId == triggerId),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                fired.TrySetResult();
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(
                    new Dictionary<string, object?>());
            });

        var invocationId = await _sut.TriggerWebhookAsync(webhookId, null, """{"k":"v"}""", null, "127.0.0.1");

        invocationId.Should().NotBeNull("a non-leader replica must resolve the webhook from the shared store, not 404");
        var invocations = await _dbContext.WebhookInvocations.Where(i => i.WebhookId == webhookId).ToListAsync();
        invocations.Should().ContainSingle().Which.StatusCode.Should().Be(202);

        (await Task.WhenAny(fired.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(fired.Task);
        await _workflowEngine.Received(1).ExecuteAsync(
            workflowId, Arg.Is<ReeveWorkflow.Abstractions.WorkflowFire?>(f => f != null && f.AutomationId == automationId && f.TriggerId == triggerId),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TriggerWebhookAsync_OnNonLeaderReplica_NotifiesWaitersBeforeItRunsTheFiresOwnWorkflow()
    {
        var webhookId = "ordered-webhook-" + Guid.NewGuid();
        var (workflowId, automationId, triggerId) = await SeedWebhookTriggerAsync(webhookId);

        var parked = new WorkflowParkedWait(
            Guid.NewGuid(), Guid.NewGuid(), WorkflowSuspensionKind.WaitForTrigger,
            new HashSet<string>(StringComparer.Ordinal) { WorkflowDependencyKeys.TriggerIdPrefix + triggerId },
            DateTimeOffset.UtcNow);
        var source = TestWakeSource.Over(parked);
        UseTriggerLane(source, NullLogger<TriggerSyncRunner>.Instance);

        var order = new List<string>();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = source.Subscribe((_, _) =>
        {
            lock (order) { order.Add("notify"); }
            notified.TrySetResult();
            return Task.CompletedTask;
        });
        _workflowEngine
            .ExecuteAsync(workflowId, Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lock (order) { order.Add("run"); }
                ran.TrySetResult();
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });

        await _sut.TriggerWebhookAsync(webhookId, null, """{"k":"v"}""", null, "127.0.0.1");

        var both = Task.WhenAll(ran.Task, notified.Task);
        (await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(both);
        lock (order)
        {
            order.Should().Equal(["notify", "run"],
                "waiters are notified before the fire's own run, so a run that suspends on this trigger cannot be resumed by the fire that started it");
        }
    }

    [Fact]
    public async Task TriggerWebhookAsync_WhoseWakeFails_SaysWhichRunsMissedTheFire_NotThatTheyWillTimeOut()
    {
        var webhookId = "failing-wake-webhook-" + Guid.NewGuid();
        var (workflowId, automationId, triggerId) = await SeedWebhookTriggerAsync(webhookId);
        StubEngineRun(workflowId, automationId, triggerId);
        var source = TestWakeSource.Failing();
        using var subscription = source.Subscribe((_, _) => Task.CompletedTask);
        var warned = new WarningLogger();
        UseTriggerLane(source, warned);

        await _sut.TriggerWebhookAsync(webhookId, null, """{"k":"v"}""", null, "127.0.0.1");

        var (warning, exception) = await warned.Next.Task.WaitAsync(TimeSpan.FromSeconds(5));
        exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("the scan failed",
            "the warning under test is the one for a wake whose scan failed, not for a source that was never resolved");
        warning.Should().Contain(triggerId.ToString()).And.Contain("a run it did not reach did not get this fire");
        warning.Should().NotContain("time out");
    }

    private sealed class WarningLogger : ILogger<TriggerSyncRunner>
    {
        public TaskCompletionSource<(string Text, Exception? Exception)> Next { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Next.TrySetResult((formatter(state, exception), exception));
        }
    }

    [Fact]
    public async Task TriggerWebhookAsync_OffersTheSharedEnvelopeToAWaitingSuspension_NotAHandRolledPair()
    {
        var webhookId = "resuming-webhook-" + Guid.NewGuid();
        var (workflowId, automationId, triggerId) = await SeedWebhookTriggerAsync(webhookId);

        StubEngineRun(workflowId, automationId, triggerId);

        var parked = new WorkflowParkedWait(
            Guid.NewGuid(), Guid.NewGuid(), WorkflowSuspensionKind.WaitForTrigger,
            new HashSet<string>(StringComparer.Ordinal) { WorkflowDependencyKeys.TriggerIdPrefix + triggerId },
            DateTimeOffset.UtcNow);

        var source = TestWakeSource.Over(parked);
        UseTriggerLane(source, NullLogger<TriggerSyncRunner>.Instance);

        WorkflowSuspensionWake? captured = null;
        var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = source.Subscribe((wake, _) =>
        {
            captured = wake;
            offered.TrySetResult();
            return Task.CompletedTask;
        });

        var invocationId = await _sut.TriggerWebhookAsync(webhookId, null, """{"k":"v"}""", null, "127.0.0.1");
        invocationId.Should().NotBeNull();

        (await Task.WhenAny(offered.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(
            offered.Task, "a webhook fire must wake a run parked on that trigger");

        captured.Should().NotBeNull();
        captured!.SuspensionId.Should().Be(parked.SuspensionId);
        captured.Reason.Should().Be(WorkflowSuspensionWakeReasons.Trigger);

        var triggerData = JsonSerializer.SerializeToElement(captured.Data)
            .GetProperty("triggerData");

        triggerData.GetProperty("id").GetString().Should().Be(triggerId.ToString());
        triggerData.GetProperty("triggerId").GetString().Should().Be(triggerId.ToString());
        triggerData.TryGetProperty("firedAt", out _).Should().BeTrue();
    }

    [Fact]
    public async Task TriggerWebhookAsync_OnNonLeaderReplica_WithInvalidSecret_DoesNotEnqueueAndStoresNothing()
    {
        var webhookId = "secured-webhook-" + Guid.NewGuid();
        await SeedWebhookTriggerAsync(webhookId, secret: "correct-secret");

        var result = await _sut.TriggerWebhookAsync(webhookId, "wrong-secret", """{"filler":"x"}""", null, "127.0.0.1");

        result.Should().BeNull();
        (await _dbContext.WebhookInvocations.AnyAsync(i => i.WebhookId == webhookId)).Should().BeFalse();
        await _workflowEngine.DidNotReceiveWithAnyArgs().ExecuteAsync(
            default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task TriggerWebhookAsync_OnNonLeaderReplica_AcceptsTheSecretOfAnEncryptedTrigger_AndRefusesAnother()
    {
        var protector = new TriggerConfigProtector(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            new TriggerPluginRegistry([new WebhookTriggerPluginFactory(Substitute.For<IWebhookTriggerService>())], []),
            NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());
        _serviceProvider.GetService(typeof(TriggerConfigProtector)).Returns(protector);
        var webhookId = "encrypted-webhook-" + Guid.NewGuid();
        var (workflowId, automationId, triggerId) = await SeedWebhookTriggerAsync(webhookId);
        var trigger = await _dbContext.AutomationTriggers.SingleAsync(t => t.Id == triggerId);
        trigger.Update("Webhook", protector.ProtectNew("Webhook", $$"""{"webhookId":"{{webhookId}}","secret":"correct-secret"}"""));
        await _dbContext.SaveChangesAsync();
        StubEngineRun(workflowId, automationId, triggerId);

        var refused = await _sut.TriggerWebhookAsync(webhookId, "wrong-secret", null, null, "127.0.0.1");
        var accepted = await _sut.TriggerWebhookAsync(webhookId, "correct-secret", null, null, "127.0.0.1");

        refused.Should().BeNull("a caller must not get in with a secret that is not the one stored");
        accepted.Should().NotBeNull("the stored ciphertext must verify against the plaintext the caller sends");
    }

    [Fact]
    public async Task TriggerWebhookAsync_DoesNotAuthenticateWithCiphertextFromALostKey()
    {
        var registry = new TriggerPluginRegistry([new WebhookTriggerPluginFactory(Substitute.For<IWebhookTriggerService>())], []);
        var oldProtector = new TriggerConfigProtector(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), registry,
            NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());
        var currentProtector = new TriggerConfigProtector(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), registry,
            NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());
        _serviceProvider.GetService(typeof(TriggerConfigProtector)).Returns(currentProtector);
        var webhookId = "lost-key-webhook-" + Guid.NewGuid();
        var (_, _, triggerId) = await SeedWebhookTriggerAsync(webhookId);
        var trigger = await _dbContext.AutomationTriggers.SingleAsync(row => row.Id == triggerId);
        var ciphertext = oldProtector.ProtectNew("Webhook", $$"""{"webhookId":"{{webhookId}}","secret":"real-secret"}""");
        trigger.Update("Webhook", ciphertext);
        await _dbContext.SaveChangesAsync();

        var result = await _sut.TriggerWebhookAsync(webhookId, ExtractSecret(ciphertext), null, null, "127.0.0.1");

        result.Should().BeNull();
        (await _dbContext.WebhookInvocations.AnyAsync(item => item.WebhookId == webhookId)).Should().BeFalse();
    }

    private static string ExtractSecret(string config)
    {
        using var document = JsonDocument.Parse(config);
        return document.RootElement.GetProperty("secret").GetString()!;
    }

    [Fact]
    public async Task GetInvocationsAsync_ReturnsInvocationsForWebhook()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();

        _sut.RegisterWebhook(webhookId, _ownerId, null, _ => Task.CompletedTask);
        await _sut.TriggerWebhookAsync(webhookId, null, null, null, "10.0.0.1");
        await _sut.TriggerWebhookAsync(webhookId, null, null, null, "10.0.0.2");

        var invocations = await _sut.GetInvocationsAsync(_ownerId, webhookId, 50);

        invocations.Should().HaveCount(2);
        invocations.Select(i => i.SourceIp).Should().BeEquivalentTo(["10.0.0.1", "10.0.0.2"]);
    }

    [Fact]
    public async Task ReplayInvocationAsync_RejectsDispatchWhenRegisteredOwnerHasChanged()
    {
        const string webhookId = "reassigned-webhook";
        var calls = 0;
        _sut.RegisterWebhook(webhookId, _ownerId, null, _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        var invocationId = await _sut.TriggerWebhookAsync(webhookId, null, null, null, null);
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 1);

        (await _sut.ReplayInvocationAsync(_ownerId, webhookId, invocationId!.Value)).Should().BeTrue();
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 2);

        _sut.RegisterWebhook(webhookId, Guid.NewGuid(), "new-secret", _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; });

        (await _sut.ReplayInvocationAsync(_ownerId, webhookId, invocationId.Value)).Should().BeFalse();
        await Spin.UntilAsync(() => _sut.BackgroundRunsForTests == 0, because: "the webhook's background hand-off never ended");
        Volatile.Read(ref calls).Should().Be(2);
    }

    [Fact]
    public async Task ReplayInvocationAsync_ResolvedFromStore_DispatchesOnlyForTheTriggersOwner()
    {
        var webhookId = "stored-webhook-" + Guid.NewGuid();
        var (workflowId, automationId, triggerId) = await SeedWebhookTriggerAsync(webhookId);
        StubEngineRun(workflowId, automationId, triggerId);
        var storedOwner = (await _dbContext.Automations.SingleAsync(a => a.Id == automationId)).CreatedByUserId;
        var formerOwner = Guid.NewGuid();
        var formerOwnersCall = new WebhookInvocation(Guid.NewGuid(), formerOwner, webhookId, DateTimeOffset.UtcNow,
            null, "former owner's body", null, 202, null);
        var storedOwnersCall = new WebhookInvocation(Guid.NewGuid(), storedOwner, webhookId, DateTimeOffset.UtcNow,
            null, "stored owner's body", null, 202, null);
        _dbContext.WebhookInvocations.AddRange(formerOwnersCall, storedOwnersCall);
        await _dbContext.SaveChangesAsync();

        (await _sut.ReplayInvocationAsync(formerOwner, webhookId, formerOwnersCall.Id)).Should().BeFalse();
        await Spin.UntilAsync(() => _sut.BackgroundRunsForTests == 0, because: "the webhook's background hand-off never ended");
        await _dispatcher.RunsFinishedAsync();
        await _workflowEngine.DidNotReceiveWithAnyArgs().ExecuteAsync(
            default, null, null, null, null, null, CancellationToken.None);

        (await _sut.ReplayInvocationAsync(storedOwner, webhookId, storedOwnersCall.Id)).Should().BeTrue();
        await Spin.UntilAsync(() => _sut.BackgroundRunsForTests == 0, because: "the webhook's background hand-off never ended");
        await _dispatcher.RunsFinishedAsync();
        await _workflowEngine.Received(1).ExecuteAsync(
            workflowId, Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReplayInvocationAsync_ReplayedInvocationFiresOriginalCallback()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        var fireCount = 0;

        _sut.RegisterWebhook(webhookId, _ownerId, null, ct =>
        {
            Interlocked.Increment(ref fireCount);
            return Task.CompletedTask;
        });

        var originalBody = """{"event":"door_opened"}""";
        await _sut.TriggerWebhookAsync(webhookId, null, originalBody, null, "192.168.1.1");
        await WaitUntilAsync(() => Volatile.Read(ref fireCount) == 1);

        var invocations = await _dbContext.WebhookInvocations
            .Where(i => i.WebhookId == webhookId)
            .ToListAsync();
        invocations.Should().HaveCount(1);
        var originalInvocationId = invocations[0].Id;

        var replayResult = await _sut.ReplayInvocationAsync(_ownerId, webhookId, originalInvocationId);

        replayResult.Should().BeTrue();
        await WaitUntilAsync(() => Volatile.Read(ref fireCount) == 2);

        var allInvocations = await _dbContext.WebhookInvocations
            .Where(i => i.WebhookId == webhookId)
            .ToListAsync();
        allInvocations.Should().HaveCount(2);
        allInvocations.All(i => i.BodyJson == originalBody).Should().BeTrue();
    }

    [Fact]
    public async Task ReplayInvocationAsync_SecretProtectedWebhook_FiresWithoutRecheckingTheSecret()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        var fireCount = 0;

        _sut.RegisterWebhook(webhookId, _ownerId, "s3cret", _ =>
        {
            Interlocked.Increment(ref fireCount);
            return Task.CompletedTask;
        });

        var originalId = await _sut.TriggerWebhookAsync(webhookId, "s3cret", "{}", null, "192.168.1.1");
        await WaitUntilAsync(() => Volatile.Read(ref fireCount) == 1);

        var replayResult = await _sut.ReplayInvocationAsync(_ownerId, webhookId, originalId!.Value);

        replayResult.Should().BeTrue();
        await WaitUntilAsync(() => Volatile.Read(ref fireCount) == 2);
        var statusCodes = await _dbContext.WebhookInvocations
            .Where(i => i.WebhookId == webhookId)
            .Select(i => i.StatusCode)
            .ToListAsync();
        statusCodes.Should().Equal(202, 202);
    }

    [Fact]
    public async Task ManagementReplay_SecretProtectedWebhookOwnedByCaller_FiresTheStoredTrigger()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        var (workflowId, automationId, triggerId) = await SeedWebhookTriggerAsync(webhookId, secret: "s3cret");
        var ownerId = (await _dbContext.Automations.SingleAsync(a => a.Id == automationId)).CreatedByUserId;
        StubEngineRun(workflowId, automationId, triggerId);
        var originalId = await _sut.TriggerWebhookAsync(webhookId, "s3cret", "{}", null, "192.168.1.1");
        var management = new WebhookManagementService(
            _dbContext, _sut, Substitute.For<IHttpContextAccessor>(),
            Options.Create(new ApplicationOptions()), NullLogger<WebhookManagementService>.Instance);

        var replayed = await management.ReplayInvocationAsync(ownerId, webhookId, originalId!.Value);

        replayed.Should().BeTrue();
        (await _dbContext.WebhookInvocations.CountAsync(i => i.WebhookId == webhookId && i.StatusCode == 202))
            .Should().Be(2, "the original call and its replay were both accepted");
    }

    [Fact]
    public async Task ReplayInvocationAsync_WithNonExistentId_ReturnsFalse()
    {
        var result = await _sut.ReplayInvocationAsync(_ownerId, "missing", Guid.NewGuid());

        result.Should().BeFalse();
    }

    [Fact]
    public async Task UnregisterWebhook_PreventsSubsequentTriggers()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        _sut.RegisterWebhook(webhookId, _ownerId, null, _ => Task.CompletedTask);

        _sut.UnregisterWebhook(webhookId);

        var result = await _sut.TriggerWebhookAsync(webhookId, null, null, null, null);
        result.Should().BeNull();
    }

    [Fact]
    public async Task RegisterWebhook_OverwriteExistingCallback_WarnsAndUsesNew()
    {
        var webhookId = "test-webhook-" + Guid.NewGuid();
        var firstFired = false;
        var secondFired = false;
        var secondSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _sut.RegisterWebhook(webhookId, _ownerId, null, _ => { firstFired = true; return Task.CompletedTask; });
        _sut.RegisterWebhook(webhookId, _ownerId, null, _ => { secondFired = true; secondSignal.TrySetResult(); return Task.CompletedTask; });

        await _sut.TriggerWebhookAsync(webhookId, null, null, null, null);

        (await Task.WhenAny(secondSignal.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(secondSignal.Task);
        firstFired.Should().BeFalse();
        secondFired.Should().BeTrue();
        _logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object?>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object?, Exception?, string>>());
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        try { await Spin.UntilAsync(condition, TimeSpan.FromMilliseconds(timeoutMs)); }
        catch (TimeoutException) { }

        condition().Should().BeTrue("the background callback should run within the timeout");
    }

    private sealed class SiblingCondition : ITriggerStateCondition
    {
        public bool Holds { get; set; }

        public string TriggerTypeId => "StateChange";

        public bool DescribesState(IReadOnlyDictionary<string, string> config) => true;

        public ValueTask<bool?> IsSatisfiedAsync(IReadOnlyDictionary<string, string> config, CancellationToken cancellationToken) =>
            ValueTask.FromResult<bool?>(Holds);
    }

    public void Dispose()
    {
        foreach (var dispatcher in _dispatchers)
        {
            dispatcher.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            dispatcher.Dispose();
        }

        _appStoppingCts.Dispose();
        _dbContext.Dispose();
    }
}
