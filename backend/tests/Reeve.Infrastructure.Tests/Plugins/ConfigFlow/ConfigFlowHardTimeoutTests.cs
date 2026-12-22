using Reeve.Infrastructure.Integrations;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using System.Collections.Concurrent;
using System.Net.Http;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed class ConfigFlowHardTimeoutTests(ITestOutputHelper output)
{
    private static readonly Guid TestUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly ITestOutputHelper _output = output;

    private sealed record CapturedLog(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<CapturedLog> Records { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Records);

        public void Dispose() { }

        private sealed class CapturingLogger(ConcurrentQueue<CapturedLog> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                sink.Enqueue(new CapturedLog(logLevel, formatter(state, exception), exception));
            }
        }
    }

    private static ConfigFlowOrchestrator BuildOrchestrator(
        ConfigFlowDialogs store,
        PluginRegistry registry,
        out CapturingLoggerProvider capturingProvider,
        IPluginManagementService? managementService = null,
        int submitTimeoutMs = 30_000,
        IAuditWriter? auditWriter = null,
        TimeProvider? time = null)
    {
        auditWriter ??= Substitute.For<IAuditWriter>();
        var mgmtService = managementService ?? Substitute.For<IPluginManagementService>();
        var options = Options.Create(new ConfigFlowOptions
        {
            TtlSeconds = 1800,
            SubmitTimeoutMs = submitTimeoutMs,
        });

        var provider = new CapturingLoggerProvider();
        capturingProvider = provider;
        var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(provider);
        });
        var orchestratorLogger = loggerFactory.CreateLogger<ConfigFlowOrchestrator>();

        var services = new ServiceCollection();
        services.AddDataProtection();
        services.AddMemoryCache();
        var sp = services.BuildServiceProvider();
        var dp = sp.GetRequiredService<IDataProtectionProvider>();
        var cache = sp.GetRequiredService<IMemoryCache>();

        var httpFactory = Substitute.For<IHttpClientFactory>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        var auditSink = Substitute.For<IPluginAuditSink>();

        var deviceStateFeed = new InfrastructureDeviceStateFeed(loggerFactory.CreateLogger<InfrastructureDeviceStateFeed>());
        var typedStateFeed = new InfrastructureTypedDeviceStateFeed(loggerFactory.CreateLogger<InfrastructureTypedDeviceStateFeed>());

        var oauthOptions = Options.Create(new PluginOAuthOptions());
        var oauthHandler = new OAuthStepHandler(
            new Reeve.Infrastructure.Tests.Plugins.OAuth.InMemoryOneTimeTokens(),
            oauthOptions,
            auditWriter,
            loggerFactory.CreateLogger<OAuthStepHandler>(),
            Reeve.Infrastructure.Tests.Plugins.OAuth.PluginOAuthEgressTests.AdmittingEveryTokenEndpoint());
        var oauthTokenStore = new PluginOAuthClientTokenStore(scopeFactory, dp, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var integrationSettings = Substitute.For<IInstanceConfigReader>();
        integrationSettings.GetInstanceConfigForEditAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new InstanceConfigReadResult(new Dictionary<string, string>(),
                new HashSet<string>(), new HashSet<string>())));
        var dbOpts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new ReeveDbContext(dbOpts);

        var flows = new Reeve.Infrastructure.Plugins.Flows.InProcessPluginFlows(registry, instanceManager);
        return new ConfigFlowOrchestrator(
            store.Cluster,
            registry,
            new RegistryTypeResolver(registry),
            dp,
            auditWriter,
            mgmtService,
            options,
            orchestratorLogger,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            loggerFactory,
            oauthHandler,
            oauthTokenStore,
            new OAuthReauthAlert(Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>(),
                scopeFactory, Substitute.For<Microsoft.Extensions.Logging.ILogger<OAuthReauthAlert>>()),
            oauthOptions,
            integrationSettings,
            dbContext,
            instanceManager,
            new KnownSecretRegistry(),
            Substitute.For<Reeve.Application.Secrets.ISecretResolver>(),
            Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(),
            new ConfigFlowEndHook(flows, new RegistryTypeResolver(registry),
                Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(), options, time ?? TimeProvider.System,
                loggerFactory.CreateLogger<ConfigFlowEndHook>()),
            Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            flows,
            time);
    }

    private static async Task<CapturedLog?> WaitForLogAsync(CapturingLoggerProvider provider, Func<CapturedLog, bool> match)
    {
        try { await Spin.UntilAsync(() => provider.Records.FirstOrDefault(match) is not null, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { return null; }
        return provider.Records.FirstOrDefault(match);
    }

    private static PluginRegistry BuildRegistry(IPluginFactory factory)
    {
        var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
        {
            [factory.PluginTypeId] = factory,
        };
        return new PluginRegistry(factories, new DiscoveryMatcherIndex([]));
    }

    private sealed class NonCooperativeEventuallyFaultsFactory(Exception toThrow) : IPluginFactory, IConfigFlowFactory
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ConfigFlowResult>? LastSubmitTask { get; private set; }

        public void Release() => release.TrySetResult();

        public string PluginTypeId => "test-noncoop-faults";
        public string DisplayName => "Non-coop Eventually Faults";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            var task = Body();
            LastSubmitTask = task;
            return task;
        }

        private async Task<ConfigFlowResult> Body()
        {
            await release.Task;
            throw toThrow;
        }
    }

    private sealed class NonCooperativeEventuallyFinishesFactory : IPluginFactory, IConfigFlowFactory
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ConfigFlowResult>? LastSubmitTask { get; private set; }

        public void Release() => release.TrySetResult();

        public string PluginTypeId => "test-noncoop-finishes";
        public string DisplayName => "Non-coop Eventually Finishes";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            var task = Body();
            LastSubmitTask = task;
            return task;
        }

        private async Task<ConfigFlowResult> Body()
        {
            await release.Task;
            return new ConfigFlowResult.Finish(new Dictionary<string, object?> { ["k"] = "v" });
        }
    }

    private sealed class CooperativeHangingFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-coop-hanging";
        public string DisplayName => "Coop Hanging Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ConfigFlowResult.Finish(new());
        }
    }

    private sealed class AsyncCooperativeFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-slow-coop";
        public string DisplayName => "Slow Coop Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            await Task.Yield();
            return new ConfigFlowResult.Finish(new());
        }
    }

    private sealed class NonCooperativeHangingFactory : IPluginFactory, IConfigFlowFactory
    {
        public Task<ConfigFlowResult>? LastSubmitTask { get; private set; }

        public string PluginTypeId => "test-noncoop-hanging";
        public string DisplayName => "Non-Cooperative Hanging Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            var task = Body();
            LastSubmitTask = task;
            return task;
        }

        private static async Task<ConfigFlowResult> Body()
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            return new ConfigFlowResult.Finish(new());
        }
    }

    [Fact]
    public async Task Probe1_outer_ct_cancellation_is_not_misreported_as_timeout()
    {
        var store = new ConfigFlowDialogs();
        var factory = new NonCooperativeHangingFactory();
        var registry = BuildRegistry(factory);
        var auditWriter = Substitute.For<IAuditWriter>();
        var orchestrator = BuildOrchestrator(store, registry, out _,
            submitTimeoutMs: 10_000, auditWriter: auditWriter);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        using var outerCts = new CancellationTokenSource();
        var submitTask = orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), outerCts.Token);
        outerCts.CancelAfter(TimeSpan.FromMilliseconds(150));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        ConfigFlowSubmitResult? result = null;
        Exception? thrown = null;
        try
        {
            result = await submitTask;
        }
        catch (Exception ex)
        {
            thrown = ex;
        }
        sw.Stop();

        sw.ElapsedMilliseconds.Should().BeLessThan(5_000,
            "outer-ct cancellation must short-circuit the orchestrator, not wait for the hard timeout");

        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.configflow.timeout"),
            Arg.Any<CancellationToken>());

        (thrown is OperationCanceledException || result is ConfigFlowSubmitResult.Error)
            .Should().BeTrue("the orchestrator must surface caller cancellation as OCE or Error, not deadlock");

        var crashedAudits = auditWriter.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .Select(c => c.GetArguments()[0] as AuditEntry)
            .Where(e => e is not null && e.Action == "plugin.configflow.crashed")
            .ToList();

        _output.WriteLine(
            $"[Probe1] thrown={thrown?.GetType().Name}, result={result?.GetType().Name}, crashedAudits={crashedAudits.Count}, elapsedMs={sw.ElapsedMilliseconds}");
    }

    [Fact]
    public async Task Probe2_noncoop_plugin_that_eventually_faults_emits_warning_with_exception()
    {
        var store = new ConfigFlowDialogs();
        var thrown = new InvalidOperationException("kaboom-after-orchestrator-returned");
        var factory = new NonCooperativeEventuallyFaultsFactory(thrown);
        var registry = BuildRegistry(factory);
        var auditWriter = Substitute.For<IAuditWriter>();
        var clock = new TimerCountingTimeProvider();
        var orchestrator = BuildOrchestrator(store, registry, out var logProvider,
            submitTimeoutMs: 100, auditWriter: auditWriter, time: clock);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var submitting = orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);
        await clock.AdvanceOnceCreatedAsync(2, TimeSpan.FromMilliseconds(100));
        var result = await submitting.WaitAsync(TimeSpan.FromSeconds(30));

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        factory.LastSubmitTask.Should().NotBeNull();
        factory.LastSubmitTask!.IsCompleted.Should().BeFalse("the hard timeout fired while the plugin still ran");

        factory.Release();
        try { await factory.LastSubmitTask!; } catch { }
        factory.LastSubmitTask!.IsFaulted.Should().BeTrue("the abandoned task should have eventually faulted");

        (await WaitForLogAsync(logProvider, w => w.Level == LogLevel.Warning
                && w.Message.Contains("Abandoned config-flow plugin task", StringComparison.Ordinal)))
            .Should().NotBeNull("the orchestrator must observe the abandoned task's fault and log a warning");
        var warnings = logProvider.Records.Where(r => r.Level == LogLevel.Warning).ToList();
        warnings.Should().Contain(w =>
                w.Message.Contains("Abandoned config-flow plugin task", StringComparison.Ordinal)
                && w.Message.Contains("faulted", StringComparison.OrdinalIgnoreCase),
            "the orchestrator must observe the abandoned task's fault and log a warning");

        warnings.Any(w => w.Exception is InvalidOperationException
            && w.Exception.Message == "kaboom-after-orchestrator-returned")
            .Should().BeTrue("the warning entry must carry the abandoned task's actual exception for diagnostics");
    }

    [Fact]
    public async Task Probe3_noncoop_plugin_that_eventually_completes_normally_emits_warning()
    {
        var store = new ConfigFlowDialogs();
        var factory = new NonCooperativeEventuallyFinishesFactory();
        var registry = BuildRegistry(factory);
        var auditWriter = Substitute.For<IAuditWriter>();
        var mgmtService = Substitute.For<IPluginManagementService>();
        var clock = new TimerCountingTimeProvider();

        var orchestrator = BuildOrchestrator(store, registry, out var logProvider,
            managementService: mgmtService,
            submitTimeoutMs: 100, auditWriter: auditWriter, time: clock);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var submitting = orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);
        await clock.AdvanceOnceCreatedAsync(2, TimeSpan.FromMilliseconds(100));
        var result = await submitting.WaitAsync(TimeSpan.FromSeconds(30));

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        factory.LastSubmitTask.Should().NotBeNull();
        factory.Release();
        await factory.LastSubmitTask!;

        factory.LastSubmitTask!.IsCompletedSuccessfully.Should().BeTrue();

        await WaitForLogAsync(logProvider, w => w.Level == LogLevel.Warning
            && w.Message.Contains("Abandoned config-flow plugin task", StringComparison.Ordinal));
        var warnings = logProvider.Records.Where(r => r.Level == LogLevel.Warning).ToList();
        warnings.Should().Contain(w =>
                w.Message.Contains("Abandoned config-flow plugin task", StringComparison.Ordinal)
                && w.Message.Contains("non-cooperative", StringComparison.OrdinalIgnoreCase),
            "an abandoned task that completes normally indicates the plugin ignored the cancellation token");

        await mgmtService.DidNotReceive().CreateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(),
            Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>());
    }

    [Fact]
    public async Task Probe4_cooperative_hanging_plugin_takes_OCE_path_and_emits_timeout_audit()
    {
        var store = new ConfigFlowDialogs();
        var factory = new CooperativeHangingFactory();
        var registry = BuildRegistry(factory);
        var auditWriter = Substitute.For<IAuditWriter>();
        var clock = new TimerCountingTimeProvider();
        var orchestrator = BuildOrchestrator(store, registry, out var logProvider,
            submitTimeoutMs: 150, auditWriter: auditWriter, time: clock);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var submitting = orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);
        await clock.AdvanceOnceCreatedAsync(2, TimeSpan.FromMilliseconds(150));
        var result = await submitting.WaitAsync(TimeSpan.FromSeconds(30));

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();

        await auditWriter.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.configflow.timeout"
                && e.EntityType == "ConfigFlow"
                && e.ActorUserId == TestUserId),
            Arg.Any<CancellationToken>());

        await Spin.UntilAsync(() => orchestrator.AbandonedObservers == 0, because: "an abandoned plugin task never finished logging");
        var noncoopWarnings = logProvider.Records.Where(r =>
            r.Level == LogLevel.Warning
            && r.Message.Contains("Abandoned config-flow plugin task", StringComparison.Ordinal)).ToList();
        noncoopWarnings.Should().BeEmpty(
            "a cooperative plugin that observes the linked token must not be tracked as an abandoned task");

        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task Probe5_determinism_5_runs_of_noncoop_hard_timeout()
    {
        const int runs = 5;
        const int timeoutMs = 200;

        for (int i = 0; i < runs; i++)
        {
            var store = new ConfigFlowDialogs();
            var factory = new NonCooperativeHangingFactory();
            var registry = BuildRegistry(factory);
            var auditWriter = Substitute.For<IAuditWriter>();
            var clock = new TimerCountingTimeProvider();
            var orchestrator = BuildOrchestrator(store, registry, out _,
                submitTimeoutMs: timeoutMs, auditWriter: auditWriter, time: clock);

            var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

            var submitting = orchestrator.SubmitAsync(TestUserId, flowId, "step1",
                new Dictionary<string, object?>(), CancellationToken.None);
            await clock.WaitForTimersAsync(2);
            clock.Advance(TimeSpan.FromMilliseconds(timeoutMs - 1));
            submitting.IsCompleted.Should().BeFalse($"run #{i} waits out its whole budget");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            var result = await submitting.WaitAsync(TimeSpan.FromSeconds(30));

            result.Should().BeOfType<ConfigFlowSubmitResult.Error>($"run #{i} ends on the hard timeout");
            await auditWriter.Received(1).WriteAsync(
                Arg.Is<AuditEntry>(e => e.Action == "plugin.configflow.timeout"),
                Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task Probe_fast_cooperative_plugin_returns_Done_not_timeout()
    {
        var store = new ConfigFlowDialogs();
        var factory = new AsyncCooperativeFactory();
        var registry = BuildRegistry(factory);
        var auditWriter = Substitute.For<IAuditWriter>();
        var mgmtService = Substitute.For<IPluginManagementService>();
        mgmtService.CreateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(),
            Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(new PluginInstanceResponse(Guid.NewGuid(), factory.PluginTypeId, factory.DisplayName,
                "Instance", true, "Healthy", null, null, DateTimeOffset.UtcNow,
                new Dictionary<string, string>()));

        var orchestrator = BuildOrchestrator(store, registry, out _,
            managementService: mgmtService,
            submitTimeoutMs: 5_000, auditWriter: auditWriter);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.configflow.timeout"),
            Arg.Any<CancellationToken>());
    }
}
