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
using PluginInstance = Reeve.Domain.Entities.PluginInstance;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using StackExchange.Redis;
using System.Net.Http;
using System.Text.Json;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    private static readonly Guid TestUserId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task Config_flow_host_services_use_an_empty_request_when_grant_resolution_throws()
    {
        var pluginFactory = Substitute.For<IPluginFactory>();
        pluginFactory.PluginTypeId.Returns("test-marketplace-plugin");
        pluginFactory.RequestedPermissions.Returns([PluginPermissions.DevicesRead]);
        var factory = Substitute.For<IPluginHostServicesFactory>();
        var host = Substitute.For<IPluginHostServices>();
        PluginHostServicesContext? captured = null;
        factory.CreateAsync(Arg.Do<PluginHostServicesContext>(context => captured = context), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(host));
        var disposedDatabase = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        disposedDatabase.Dispose();
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(pluginFactory),
            database: disposedDatabase, hostServicesFactory: factory);
        var method = typeof(ConfigFlowOrchestrator).GetMethod("CreateHostServicesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        await ((Task<IPluginHostServices>)method.Invoke(orchestrator, ["flow", Guid.NewGuid(), pluginFactory.PluginTypeId,
            CancellationToken.None])!);

        captured.Should().NotBeNull();
        captured!.Requested.Codes.Should().BeEmpty();
    }

    private static ConfigFlowOrchestrator BuildOrchestrator(
        IConfigFlowStore store,
        PluginRegistry registry,
        IPluginManagementService? managementService = null,
        int submitTimeoutMs = 30_000,
        int maxConcurrent = 5,
        IAuditWriter? auditWriter = null,
        IPluginInstanceManager? pluginInstanceManager = null,
        Reeve.Application.Abstractions.IReplicaRequestRelay? replicaRelay = null,
        IConnectionMultiplexer? redis = null,
        IDataProtectionProvider? dataProtection = null,
        IInstalledPluginTypeResolver? typeResolver = null,
        ReeveDbContext? database = null,
        IInstanceConfigReader? instanceSettings = null,
        IPluginHostServicesFactory? hostServicesFactory = null,
        Reeve.Application.Secrets.ISecretResolver? secretResolver = null,
        Reeve.Application.Authorization.IAuthorizationService? authorization = null,
        ILoggerFactory? logs = null,
        Reeve.Application.Abstractions.IKnownSecretRegistry? knownSecrets = null,
        int endHookTimeoutMs = 5_000,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null,
        int reconciliationIntervalSeconds = 60,
        TimeProvider? time = null,
        TimeProvider? submitClock = null,
        Reeve.Infrastructure.Plugins.OAuth.IPluginOAuthEgress? oauthEgress = null,
        Reeve.Application.Configuration.IDeploymentCapabilities? capabilities = null,
        Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory? issueRegistries = null,
        Reeve.Infrastructure.Plugins.Flows.IPluginFlows? pluginFlows = null)
    {
        auditWriter ??= Substitute.For<IAuditWriter>();
        var mgmtService = managementService ?? Substitute.For<IPluginManagementService>();
        var options = Options.Create(new ConfigFlowOptions
        {
            TtlSeconds = 1800,
            MaxConcurrentPerUser = maxConcurrent,
            SubmitTimeoutMs = submitTimeoutMs,
            EndHookTimeoutMs = endHookTimeoutMs,
            ReconciliationIntervalSeconds = reconciliationIntervalSeconds,
        });
        var loggerFactory = logs ?? LoggerFactory.Create(_ => { });
        var orchestratorLogger = loggerFactory.CreateLogger<ConfigFlowOrchestrator>();

        var services = new ServiceCollection();
        services.AddDataProtection();
        services.AddMemoryCache();
        var sp = services.BuildServiceProvider();
        var dp = dataProtection ?? sp.GetRequiredService<IDataProtectionProvider>();
        var cache = sp.GetRequiredService<IMemoryCache>();

        redis ??= new FlowEndClaims().Multiplexer;
        if (store is InMemoryConfigFlowStore inMemory)
        {
            inMemory.Claims = redis;
        }

        var httpFactory = Substitute.For<IHttpClientFactory>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var instanceManager = pluginInstanceManager ?? Substitute.For<IPluginInstanceManager>();
        var auditSink = Substitute.For<IPluginAuditSink>();

        var deviceStateFeed = new InfrastructureDeviceStateFeed(loggerFactory.CreateLogger<InfrastructureDeviceStateFeed>());
        var typedStateFeed = new InfrastructureTypedDeviceStateFeed(loggerFactory.CreateLogger<InfrastructureTypedDeviceStateFeed>());

        var oauthOptions = Options.Create(new PluginOAuthOptions());
        var oauthHandler = new OAuthStepHandler(
            redis,
            oauthOptions,
            auditWriter,
            loggerFactory.CreateLogger<OAuthStepHandler>(),
            oauthEgress ?? Reeve.Infrastructure.Tests.Plugins.OAuth.PluginOAuthEgressTests.AdmittingEveryTokenEndpoint());
        var oauthTokenStore = new PluginOAuthClientTokenStore(scopeFactory, dp, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var integrationSettings = instanceSettings;
        if (integrationSettings is null)
        {
            integrationSettings = Substitute.For<IInstanceConfigReader>();
            integrationSettings.GetInstanceConfigForEditAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new InstanceConfigReadResult(new Dictionary<string, string>(),
                    new HashSet<string>(), new HashSet<string>())));
        }
        var dbOpts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = database ?? new ReeveDbContext(dbOpts);
        scopeFactory.CreateScope().ServiceProvider.GetService(typeof(ReeveDbContext)).Returns(dbContext);
        scopeFactory.CreateScope().ServiceProvider.GetService(typeof(IAuditWriter)).Returns(auditWriter);

        var relay = replicaRelay ?? Substitute.For<Reeve.Application.Abstractions.IReplicaRequestRelay>();
        if (relay.Local is null)
        {
            relay.Local.Returns(new Reeve.Application.Abstractions.ReplicaProcess("test-replica", Guid.NewGuid()));
        }

        if (relay.SendOverhead == TimeSpan.Zero)
        {
            relay.SendOverhead.Returns(RelaySendOverhead);
        }

        var resolver = typeResolver ?? new RegistryTypeResolver(registry);
        var flows = pluginFlows ?? new Reeve.Infrastructure.Plugins.Flows.InProcessPluginFlows(registry, instanceManager);
        var runner = new ConfigFlowEndHookRunner(
            redis, relay, flows, resolver, lifetime ?? Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
            options, time ?? TimeProvider.System, loggerFactory.CreateLogger<ConfigFlowEndHookRunner>());
        var built = new ConfigFlowOrchestrator(
            store,
            registry,
            resolver,
            dp,
            auditWriter,
            mgmtService,
            options,
            orchestratorLogger,
            hostServicesFactory ?? Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            redis,
            loggerFactory,
            oauthHandler,
            oauthTokenStore,
            new OAuthReauthAlert(issueRegistries ?? Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>(),
                scopeFactory, loggerFactory.CreateLogger<OAuthReauthAlert>()),
            oauthOptions,
            integrationSettings,
            dbContext,
            instanceManager,
            relay,
            knownSecrets ?? new KnownSecretRegistry(),
            secretResolver ?? Substitute.For<Reeve.Application.Secrets.ISecretResolver>(),
            authorization ?? Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(),
            runner,
            capabilities ?? Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            flows,
            submitClock);
        Runners.Add(built, runner);
        return built;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ConfigFlowOrchestrator, ConfigFlowEndHookRunner> Runners = new();

    private static Task Settled(ConfigFlowOrchestrator orchestrator) => RunnerOf(orchestrator).WhenIdleAsync().WaitAsync(Patience);

    private static readonly TimeSpan RelaySendOverhead = TimeSpan.FromSeconds(10);

    private static ConfigFlowEndHookRunner RunnerOf(ConfigFlowOrchestrator orchestrator) =>
        Runners.TryGetValue(orchestrator, out var runner) ? runner : throw new InvalidOperationException("Not built by BuildOrchestrator.");

    private static PluginRegistry BuildRegistry(IPluginFactory factory)
    {
        var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
        {
            [factory.PluginTypeId] = factory,
        };
        return new PluginRegistry(factories, new DiscoveryMatcherIndex([]));
    }

    private sealed class SensitiveOptionsFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-sensitive-options";
        public string DisplayName => "Sensitive options";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
            [new PluginConfigField("Password", "Password", PluginConfigFieldType.Password, false, true, null, null)];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("options", "Options", []);
        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct) =>
            Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
    }

    private sealed class TwoStepPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-two-step";
        public string DisplayName => "Two Step Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Not needed for config-flow tests.");

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1",
            [new PluginConfigField("name", "Name", PluginConfigFieldType.Text, true, false, null, null)]);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            if (stepId == "step1")
            {
                var step2 = ConfigFlowStep.InfoMessage("step2", "Press button");
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(step2));
            }
            if (stepId == "step2")
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?> { ["name"] = "done" }));
            }
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Unknown step."));
        }
    }

    private sealed class SensitiveCarryPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-sensitive-carry";
        public string DisplayName => "Sensitive Carry";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Credentials",
            [new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, true, true, null, null)]);

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            if (stepId == "step1")
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(
                    ConfigFlowStep.InfoMessage("step2", "Finish")));
            }

            var secret = context.PriorStepAnswers["step1"]["secret"]?.ToString();
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(
                new Dictionary<string, object?> { ["secret"] = secret }));
        }
    }

    private sealed class RetryThenSucceedPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        private int _callCount;

        public string PluginTypeId => "test-retry";
        public string DisplayName => "Retry Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1",
            [new PluginConfigField("val", "Value", PluginConfigFieldType.Text, true, false, null, null)]);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            _callCount++;
            if (_callCount == 1)
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Retry("Please try again."));
            }
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?> { ["val"] = answers["val"] }));
        }
    }

    private sealed class ErrorPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-error";
        public string DisplayName => "Error Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
            => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Something went wrong."));
    }

    private sealed class HangingPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-hanging";
        public string DisplayName => "Hanging Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public async Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ConfigFlowResult.Finish(new());
        }
    }

    private sealed class NonCooperativeHangingPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public Task<ConfigFlowResult>? LastSubmitTask { get; private set; }

        public string PluginTypeId => "test-non-cooperative-hanging";
        public string DisplayName => "Non-Cooperative Hanging Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            var task = NonCooperativeBodyAsync();
            LastSubmitTask = task;
            return task;
        }

        private static async Task<ConfigFlowResult> NonCooperativeBodyAsync()
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            return new ConfigFlowResult.Finish(new());
        }
    }

    private sealed class ThrowingPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-throwing";
        public string DisplayName => "Throwing Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
            => throw new InvalidOperationException("Test crash in async context.");
    }

    private sealed class CredentialsThenOAuth2PluginFactory(string oauthSecretField, bool viaInfoStep = false)
        : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-credentials-oauth2";
        public string DisplayName => "Credentials then OAuth2";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        [
            new PluginConfigField("clientId", "Client id", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("clientSecret", "Client secret", PluginConfigFieldType.Password, true, true, null, null),
        ];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("credentials", "Credentials", [.. ConfigurationSchema]);

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            if (stepId == "credentials" && viaInfoStep)
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("confirm", "Confirm")));
            var source = stepId == "credentials" ? answers : context.PriorStepAnswers["credentials"];
            var definition = new OAuth2StepDefinition(
                new Uri("https://provider.example/authorize"), new Uri("https://provider.example/token"),
                source["clientId"]!.ToString()!, source[oauthSecretField]!.ToString()!, ["read"]);
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(
                ConfigFlowStep.OAuth2("oauth", "Connect", definition)));
        }
    }

    private sealed class OAuth2BackNavPluginFactory(IReadOnlyList<string>? requestedHosts = null) : IPluginFactory, IConfigFlowFactory
    {
        public int Step1SubmitCount { get; private set; }

        public IReadOnlyList<string> RequestedHosts => requestedHosts ?? [];

        public string PluginTypeId => "test-oauth2-backnav";
        public string DisplayName => "OAuth2 Back-Nav Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1",
            [new PluginConfigField("name", "Name", PluginConfigFieldType.Text, true, false, null, null)]);

        private static readonly OAuth2StepDefinition OAuthDefinition = new(
            new Uri("https://provider.example/authorize"),
            new Uri("https://provider.example/token"),
            "client-id",
            "client-secret",
            ["read"]);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            if (stepId == "step1")
            {
                Step1SubmitCount++;
                var oauthStep = ConfigFlowStep.OAuth2("oauth-step", "Connect", OAuthDefinition, allowBack: true);
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(oauthStep));
            }
            if (stepId == "oauth-step")
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
            }
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Unknown step."));
        }
    }

    private sealed class InMemoryConfigFlowStore : IConfigFlowStore
    {
        private readonly Dictionary<string, ConfigFlowState> _flows = new();
        private readonly Dictionary<Guid, HashSet<string>> _slots = new();
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public void RoundTrip(string flowId)
        {
            var json = JsonSerializer.Serialize(_flows[flowId], JsonOptions);
            _flows[flowId] = JsonSerializer.Deserialize<ConfigFlowState>(json, JsonOptions)!;
        }

        public bool FailNextSave { get; set; }

        public bool CountLooksEmpty { get; set; }

        public Action<string>? BeforeUpdate { get; set; }

        public bool FailNextDelete { get; set; }

        public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

        public Dictionary<string, DateTimeOffset> Deadlines { get; } = new();

        public Task<IReadOnlyList<string>> GetFlowsPastDeadlineAsync(DateTimeOffset now, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(Deadlines.Where(d => d.Value <= now).OrderBy(d => d.Value).Take(limit).Select(d => d.Key).ToList());

        public Task<DateTimeOffset?> GetDeadlineAsync(string flowId, CancellationToken ct)
            => Task.FromResult<DateTimeOffset?>(Deadlines.TryGetValue(flowId, out var at) ? at : null);

        public Task RemoveDeadlineAsync(string flowId, CancellationToken ct)
        {
            Deadlines.Remove(flowId);
            return Task.CompletedTask;
        }

        public Task<ConfigFlowState?> GetAsync(string flowId, CancellationToken ct)
            => Task.FromResult(_flows.TryGetValue(flowId, out var s) ? s : null);

        public Task CreateAsync(ConfigFlowState state, CancellationToken ct)
        {
            ThrowIfNextSaveFails();
            if (!_flows.TryAdd(state.FlowId, state))
            {
                throw new InvalidOperationException($"A config flow '{state.FlowId}' is already stored.");
            }

            Deadlines[state.FlowId] = Now() + TimeSpan.FromSeconds(1800);
            return Task.CompletedTask;
        }

        public Task SaveStepAsync(ConfigFlowState state, Reeve.Application.Abstractions.ReplicaProcess owner, CancellationToken ct)
        {
            ThrowIfNextSaveFails();
            BeforeUpdate?.Invoke(state.FlowId);
            if (!_flows.TryGetValue(state.FlowId, out var stored))
            {
                throw new ConfigFlowNotFoundException(state.FlowId);
            }

            if (stored.Owner != owner)
            {
                throw new Reeve.Application.Abstractions.FlowOwnerLostException(state.FlowId);
            }

            _flows[state.FlowId] = state with { Owner = owner };
            Deadlines[state.FlowId] = Now() + TimeSpan.FromSeconds(1800);
            return Task.CompletedTask;
        }

        public IConnectionMultiplexer? Claims { get; set; }

        public Task<bool> ClaimEndAsOwnerAsync(
            string flowId, Reeve.Application.Abstractions.ReplicaProcess owner, string endClaimKey, string endClaimValue, TimeSpan endClaimTtl, CancellationToken ct)
        {
            if (!_flows.TryGetValue(flowId, out var stored))
            {
                return Task.FromResult(false);
            }

            if (stored.Owner != owner)
            {
                throw new Reeve.Application.Abstractions.FlowOwnerLostException(flowId);
            }

            return Claims!.GetDatabase().StringSetAsync(endClaimKey, endClaimValue, endClaimTtl, false, When.NotExists, CommandFlags.None);
        }

        private void ThrowIfNextSaveFails()
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new InvalidOperationException("save failed");
            }
        }

        public Task<Reeve.Application.Abstractions.FlowOwnerChange> ChangeOwnerAsync(
            string flowId, Reeve.Application.Abstractions.ReplicaProcess? from, Reeve.Application.Abstractions.ReplicaProcess to, CancellationToken ct)
        {
            if (!_flows.TryGetValue(flowId, out var state))
                return Task.FromResult(Reeve.Application.Abstractions.FlowOwnerChange.Gone);
            if (state.Owner != to && state.Owner != from)
                return Task.FromResult(Reeve.Application.Abstractions.FlowOwnerChange.OwnedByAnother);
            _flows[flowId] = state with { Owner = to };
            return Task.FromResult(Reeve.Application.Abstractions.FlowOwnerChange.Changed);
        }

        public Task DeleteAsync(string flowId, CancellationToken ct)
        {
            if (FailNextDelete)
            {
                FailNextDelete = false;
                throw new InvalidOperationException("delete failed");
            }

            _flows.Remove(flowId);
            Deadlines.Remove(flowId);
            return Task.CompletedTask;
        }

        public Task<bool> TryReserveUserFlowSlotAsync(Guid userId, string flowId, int cap, CancellationToken ct)
        {
            if (!_slots.TryGetValue(userId, out var held))
            {
                held = new HashSet<string>(StringComparer.Ordinal);
                _slots[userId] = held;
            }

            if (held.Contains(flowId))
            {
                return Task.FromResult(true);
            }

            if (held.Count >= cap)
            {
                return Task.FromResult(false);
            }

            held.Add(flowId);
            return Task.FromResult(true);
        }

        public Task ReleaseUserFlowSlotAsync(Guid userId, string flowId, CancellationToken ct)
        {
            if (_slots.TryGetValue(userId, out var held))
            {
                held.Remove(flowId);
            }

            return Task.CompletedTask;
        }

        public Task<long> GetUserFlowCountAsync(Guid userId, CancellationToken ct)
        {
            var count = _slots.TryGetValue(userId, out var held) ? held.Count : 0;
            return Task.FromResult(CountLooksEmpty ? 0L : count);
        }

        public long CountFor(Guid userId) => _slots.TryGetValue(userId, out var held) ? held.Count : 0;

        public Task<int> ReconcileUserFlowSlotsAsync(Guid userId, IReadOnlyCollection<string> activeFlowIds, CancellationToken ct)
            => Task.FromResult(0);

        public Task<IReadOnlyList<string>> GetActiveFlowIdsForUserAsync(Guid userId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(_flows.Values
                .Where(f => f.UserId == userId)
                .Select(f => f.FlowId)
                .ToList());

        public bool HasFlow(string flowId) => _flows.ContainsKey(flowId);

        public ConfigFlowState Peek(string flowId) => _flows[flowId];

        public void Replace(ConfigFlowState state) => _flows[state.FlowId] = state;
    }

    [Fact]
    public async Task Start_returns_flow_id_and_first_step()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var (flowId, firstStep) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        flowId.Should().NotBeNullOrEmpty();
        firstStep.Id.Should().Be("step1");
        firstStep.Mode.Should().Be(ConfigFlowStepMode.Form);
        store.HasFlow(flowId).Should().BeTrue();
    }

    [Fact]
    public async Task GenerateFlowId_produces_22_char_base64url_string()
    {
        var id = ConfigFlowOrchestrator.GenerateFlowId();
        id.Should().HaveLength(22);
        id.Should().MatchRegex("^[A-Za-z0-9_-]{22}$");
    }

    [Fact]
    public async Task Happy_path_start_submit_submit_finish_creates_instance()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);

        var instanceId = Guid.NewGuid();
        var mgmtService = Substitute.For<IPluginManagementService>();
        mgmtService.CreateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(new PluginInstanceResponse(instanceId, factory.PluginTypeId, factory.DisplayName,
                "Two Step Plugin Instance", true, "Healthy", null, null, DateTimeOffset.UtcNow,
                new Dictionary<string, string>()));

        var orchestrator = BuildOrchestrator(store, registry, mgmtService);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result1 = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["name"] = "test" }, CancellationToken.None);

        result1.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        ((ConfigFlowSubmitResult.NextStep)result1).Step.Id.Should().Be("step2");

        var result2 = await orchestrator.SubmitAsync(TestUserId, flowId, "step2",
            new Dictionary<string, object?>(), CancellationToken.None);

        result2.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        ((ConfigFlowSubmitResult.Done)result2).PluginInstanceId.Should().Be(instanceId);

        ((ConfigFlowSubmitResult.Done)result2).ActionResult.Should().BeNull(
            because: "config-flow FinalConfig may contain secrets and must not be surfaced to clients");

        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task Sensitive_answer_from_step_one_survives_state_round_trip_for_step_two_finish()
    {
        const string secret = "flow-secret";
        var store = new InMemoryConfigFlowStore();
        var factory = new SensitiveCarryPluginFactory();
        var instanceId = Guid.NewGuid();
        var management = Substitute.For<IPluginManagementService>();
        management.CreateInstanceAsync(TestUserId, Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(new PluginInstanceResponse(instanceId, factory.PluginTypeId, factory.DisplayName,
                "Sensitive Carry", true, "Healthy", null, null, DateTimeOffset.UtcNow,
                new Dictionary<string, string>()));
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), management);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var next = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["secret"] = secret }, CancellationToken.None);
        next.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        store.RoundTrip(flowId);

        var finish = await orchestrator.SubmitAsync(TestUserId, flowId, "step2",
            new Dictionary<string, object?>(), CancellationToken.None);

        finish.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        await management.Received(1).CreateInstanceAsync(TestUserId,
            Arg.Is<CreatePluginInstanceRequest>(request => request.Config["secret"] == secret),
            Arg.Any<CancellationToken>(), Arg.Is<IReadOnlyCollection<string>?>(names => names!.Contains("secret")));
    }

    [Fact]
    public async Task Options_flow_finish_hands_the_management_service_the_sensitive_names_its_steps_declared()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new SensitiveCarryPluginFactory();
        var instanceId = Guid.NewGuid();
        var management = Substitute.For<IPluginManagementService>();
        var existing = new PluginInstanceResponse(instanceId, factory.PluginTypeId, factory.DisplayName,
            "Existing", true, "Healthy", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>());
        management.GetInstanceAsync(TestUserId, instanceId, Arg.Any<CancellationToken>()).Returns(existing);
        management.UpdateInstanceAsync(TestUserId, instanceId, Arg.Any<UpdatePluginInstanceRequest>(),
                Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(existing);
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), management);

        var (flowId, _) = await orchestrator.StartOptionsFlowAsync(TestUserId, instanceId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["secret"] = "options-secret" }, CancellationToken.None);
        var finish = await orchestrator.SubmitAsync(TestUserId, flowId, "step2",
            new Dictionary<string, object?>(), CancellationToken.None);

        finish.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        await management.Received(1).UpdateInstanceAsync(TestUserId, instanceId,
            Arg.Is<UpdatePluginInstanceRequest>(request => request.Config["secret"] == "options-secret"),
            Arg.Any<CancellationToken>(),
            Arg.Is<IReadOnlyCollection<string>?>(names => names!.Contains("secret")));
    }

    [Fact]
    public async Task Submit_returns_Retry_when_plugin_returns_Retry()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new RetryThenSucceedPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["val"] = "bad" }, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Retry>();
        ((ConfigFlowSubmitResult.Retry)result).Message.Should().Be("Please try again.");

        store.HasFlow(flowId).Should().BeTrue();
    }

    [Fact]
    public async Task Submit_Retry_then_succeeds_on_second_call()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new RetryThenSucceedPluginFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var mgmtService = Substitute.For<IPluginManagementService>();
        mgmtService.CreateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(new PluginInstanceResponse(instanceId, factory.PluginTypeId, factory.DisplayName,
                "Retry Plugin Instance", true, "Healthy", null, null, DateTimeOffset.UtcNow,
                new Dictionary<string, string>()));
        var orchestrator = BuildOrchestrator(store, registry, mgmtService);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["val"] = "bad" }, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["val"] = "good" }, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Done>();
    }

    [Fact]
    public async Task Submit_returns_Error_and_invalidates_flow_when_plugin_returns_Error()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ErrorPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        ((ConfigFlowSubmitResult.Error)result).Message.Should().Be("Something went wrong.");

        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task Submit_after_Error_throws_ConfigFlowNotFoundException()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ErrorPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        var act = async () => await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowNotFoundException>();
    }

    [Fact]
    public async Task Abort_invalidates_flow_and_subsequent_submit_throws_404()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);

        store.HasFlow(flowId).Should().BeFalse();

        var act = async () => await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowNotFoundException>();
    }

    [Fact]
    public async Task Abort_frees_the_flow_slot()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), maxConcurrent: 1);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        store.CountFor(TestUserId).Should().Be(1);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);

        store.CountFor(TestUserId).Should().Be(0, "an aborted flow holds no slot");

        var (next, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        store.HasFlow(next).Should().BeTrue("the freed slot admits the next start at a cap of one");
    }

    [Fact]
    public async Task Submit_with_unknown_flow_id_throws_ConfigFlowNotFoundException()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var act = async () => await orchestrator.SubmitAsync(TestUserId, "nonexistent-flow-id", "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowNotFoundException>();
    }

    [Fact]
    public async Task Submit_by_wrong_user_throws_ConfigFlowAccessDeniedException()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var anotherUserId = Guid.NewGuid();
        var act = async () => await orchestrator.SubmitAsync(anotherUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowAccessDeniedException>();
    }

    [Fact]
    public async Task A_start_that_passed_the_early_check_is_still_refused_at_the_cap()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), maxConcurrent: 2);
        await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        store.CountLooksEmpty = true;

        var act = async () => await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowCapExceededException>(
            "the early read can be stale under a race; the reservation taken with the save is what holds the cap");
        store.CountFor(TestUserId).Should().Be(2);
    }

    [Fact]
    public async Task A_start_whose_save_fails_gives_its_flow_slot_back()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), maxConcurrent: 1);
        store.FailNextSave = true;

        var failed = async () => await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await failed.Should().ThrowAsync<InvalidOperationException>();

        store.CountFor(TestUserId).Should().Be(0, "no flow was saved, so no slot may stay taken");
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        store.HasFlow(flowId).Should().BeTrue("the only slot must be free again for the next start");
    }

    [Fact]
    public async Task A_step_applied_to_a_flow_aborted_meanwhile_answers_not_found()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory));
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        store.BeforeUpdate = id => store.DeleteAsync(id, default);

        var act = async () => await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["name"] = "n" }, CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowNotFoundException>();
        store.HasFlow(flowId).Should().BeFalse("the aborted flow must not be written back");
    }

    [Fact]
    public async Task Start_throws_ConfigFlowCapExceededException_when_user_exceeds_limit()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry, maxConcurrent: 2);

        await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var act = async () => await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowCapExceededException>();
    }

    [Fact]
    public async Task Submit_on_hanging_plugin_returns_Error_after_timeout()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new HangingPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry, submitTimeoutMs: 100);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        ((ConfigFlowSubmitResult.Error)result).Message.Should().ContainAny("timed out", "operation timed out", "timeout");

        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task Submit_on_non_cooperative_hanging_plugin_hard_timeouts_and_audits()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new NonCooperativeHangingPluginFactory();
        var registry = BuildRegistry(factory);
        var auditWriter = Substitute.For<IAuditWriter>();
        const int timeoutMs = 200;
        var orchestrator = BuildOrchestrator(store, registry, submitTimeoutMs: timeoutMs, auditWriter: auditWriter);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);
        stopwatch.Stop();

        stopwatch.ElapsedMilliseconds.Should().BeLessThan(timeoutMs + 5_000,
            "the orchestrator must return within SubmitTimeoutMs + 5s even when the plugin ignores the cancellation token");

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        ((ConfigFlowSubmitResult.Error)result).Message.Should().ContainAny("timed out", "operation timed out", "timeout");

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e =>
                e.Action == "plugin.configflow.timeout"
                && e.EntityType == "ConfigFlow"
                && e.ActorUserId == TestUserId),
            Arg.Any<CancellationToken>());

        store.HasFlow(flowId).Should().BeFalse();

        factory.LastSubmitTask.Should().NotBeNull();
        factory.LastSubmitTask!.IsCompleted.Should().BeFalse(
            "the orchestrator must NOT have awaited the abandoned plugin task — it should still be running in the background");
    }

    [Fact]
    public async Task Submit_on_crashing_plugin_returns_generic_Error_without_leak()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ThrowingPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        var errMsg = ((ConfigFlowSubmitResult.Error)result).Message;

        errMsg.Should().NotContain("Test crash in async context.");
        errMsg.Should().Contain("internal error");

        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task EncryptAnswers_prefixes_sensitive_fields_with_enc_prefix()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);

        var orchestrator = BuildOrchestrator(store, registry);

        var answers = new Dictionary<string, object?> { ["password"] = "s3cr3t", ["name"] = "plaintext" };
        var encrypted = orchestrator.EncryptAnswers(answers, ["password"]);

        encrypted["password"].Should().BeOfType<string>()
            .Which.Should().StartWith(ConfigFlowOrchestrator.EncryptedPrefix);
        encrypted["name"].Should().Be("plaintext");
    }

    [Fact]
    public async Task DecryptAnswers_decrypts_sensitive_values_transparently()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var original = new Dictionary<string, object?> { ["password"] = "MySecret123" };
        var encrypted = orchestrator.EncryptAnswers(original, ["password"]);

        var decrypted = orchestrator.DecryptAnswers(encrypted);

        decrypted["password"].Should().Be("MySecret123");
    }

    [Fact]
    public void DecryptAnswers_fails_when_a_secret_is_unreadable()
    {
        var store = new InMemoryConfigFlowStore();
        var registry = BuildRegistry(new TwoStepPluginFactory());
        var writer = BuildOrchestrator(store, registry, dataProtection: new EphemeralDataProtectionProvider());
        var reader = BuildOrchestrator(store, registry, dataProtection: new EphemeralDataProtectionProvider());
        var encrypted = writer.EncryptAnswers(new Dictionary<string, object?> { ["password"] = "sentinel-secret" }, ["password"]);

        var act = () => reader.DecryptAnswers(encrypted);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*password*Restart*");
    }

    [Fact]
    public async Task EncryptAnswers_encrypts_JsonElement_of_string_kind()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var jsonDoc = System.Text.Json.JsonDocument.Parse("\"s3cr3t-from-http\"");
        var stringElement = jsonDoc.RootElement.Clone();
        var answers = new Dictionary<string, object?>
        {
            ["password"] = stringElement,
            ["name"] = "plaintext",
        };

        var encrypted = orchestrator.EncryptAnswers(answers, ["password"]);

        encrypted["password"].Should().BeOfType<string>()
            .Which.Should().StartWith(ConfigFlowOrchestrator.EncryptedPrefix)
            .And.NotContain("s3cr3t-from-http",
                "plaintext sentinel must not appear in the encrypted envelope");
        ((string)encrypted["password"]!).Should().NotStartWith(
            ConfigFlowOrchestrator.EncryptedPrefix + ConfigFlowOrchestrator.JsonElementMarker,
            "string-kind JsonElement encrypts without the j: sub-marker");
        encrypted["name"].Should().Be("plaintext");
    }

    [Fact]
    public async Task DecryptAnswers_round_trips_JsonElement_of_string_kind_back_to_string()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var jsonDoc = System.Text.Json.JsonDocument.Parse("\"MySecretFromHttp\"");
        var stringElement = jsonDoc.RootElement.Clone();
        var answers = new Dictionary<string, object?> { ["password"] = stringElement };

        var encrypted = orchestrator.EncryptAnswers(answers, ["password"]);
        var decrypted = orchestrator.DecryptAnswers(encrypted);

        decrypted["password"].Should().Be("MySecretFromHttp");
    }

    [Theory]
    [InlineData("12345", System.Text.Json.JsonValueKind.Number)]
    [InlineData("true", System.Text.Json.JsonValueKind.True)]
    [InlineData("false", System.Text.Json.JsonValueKind.False)]
    [InlineData("[1,2,3]", System.Text.Json.JsonValueKind.Array)]
    [InlineData("{\"k\":\"v\"}", System.Text.Json.JsonValueKind.Object)]
    public async Task EncryptAnswers_encrypts_non_string_JsonElement_kinds_with_j_marker(
        string rawJson, System.Text.Json.JsonValueKind expectedKind)
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var jsonDoc = System.Text.Json.JsonDocument.Parse(rawJson);
        var element = jsonDoc.RootElement.Clone();
        element.ValueKind.Should().Be(expectedKind,
            "test fixture sanity — the raw JSON should parse to the expected kind");
        var answers = new Dictionary<string, object?> { ["payload"] = element };

        var encrypted = orchestrator.EncryptAnswers(answers, ["payload"]);

        encrypted["payload"].Should().BeOfType<string>()
            .Which.Should().StartWith(
                ConfigFlowOrchestrator.EncryptedPrefix + ConfigFlowOrchestrator.JsonElementMarker,
                "non-string JsonElement kinds use the `enc:j:` envelope so the decrypt path can reparse");
        ((string)encrypted["payload"]!).Should().NotContain(rawJson,
            "plaintext raw JSON must not appear in the encrypted envelope");
    }

    [Theory]
    [InlineData("12345", System.Text.Json.JsonValueKind.Number)]
    [InlineData("true", System.Text.Json.JsonValueKind.True)]
    [InlineData("false", System.Text.Json.JsonValueKind.False)]
    [InlineData("[1,2,3]", System.Text.Json.JsonValueKind.Array)]
    [InlineData("{\"k\":\"v\"}", System.Text.Json.JsonValueKind.Object)]
    public async Task DecryptAnswers_reparses_non_string_JsonElement_kinds_back_to_JsonElement(
        string rawJson, System.Text.Json.JsonValueKind expectedKind)
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var jsonDoc = System.Text.Json.JsonDocument.Parse(rawJson);
        var element = jsonDoc.RootElement.Clone();
        var answers = new Dictionary<string, object?> { ["payload"] = element };

        var encrypted = orchestrator.EncryptAnswers(answers, ["payload"]);
        var decrypted = orchestrator.DecryptAnswers(encrypted);

        decrypted["payload"].Should().BeOfType<System.Text.Json.JsonElement>()
            .Which.ValueKind.Should().Be(expectedKind);
        ((System.Text.Json.JsonElement)decrypted["payload"]!).GetRawText().Should().Be(rawJson);
    }

    [Fact]
    public async Task DecryptAnswers_decrypts_encrypted_string_surfaced_as_JsonElement_after_redis_roundtrip()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var original = new Dictionary<string, object?> { ["password"] = "MySecret123" };
        var encrypted = orchestrator.EncryptAnswers(original, ["password"]);

        var serialised = System.Text.Json.JsonSerializer.Serialize(encrypted);
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(serialised)!;
        roundTripped["password"].Should().BeOfType<System.Text.Json.JsonElement>(
            "sanity — System.Text.Json deserialises object? to JsonElement");

        var decrypted = orchestrator.DecryptAnswers(roundTripped);

        decrypted["password"].Should().Be("MySecret123",
            "the orchestrator must look through the JsonElement envelope to surface the original cleartext string");
    }

    [Fact]
    public async Task EncryptAnswers_leaves_null_JsonElement_as_null()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var jsonDoc = System.Text.Json.JsonDocument.Parse("null");
        var nullElement = jsonDoc.RootElement.Clone();
        var answers = new Dictionary<string, object?> { ["secret"] = nullElement };

        var encrypted = orchestrator.EncryptAnswers(answers, ["secret"]);

        encrypted["secret"].Should().BeNull();
    }

    [Fact]
    public async Task EncryptAnswers_leaves_empty_string_JsonElement_unencrypted()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var jsonDoc = System.Text.Json.JsonDocument.Parse("\"\"");
        var emptyStringElement = jsonDoc.RootElement.Clone();
        var answers = new Dictionary<string, object?> { ["secret"] = emptyStringElement };

        var encrypted = orchestrator.EncryptAnswers(answers, ["secret"]);

        encrypted["secret"].Should().Be(string.Empty);
    }

    [Fact]
    public void ComputeFinishSensitiveFieldNames_returns_empty_when_state_has_no_sensitive_fields()
    {
        var state = new ConfigFlowState
        {
            FlowId = "x",
            PluginTypeId = "p",
            CurrentStepId = "s",
            UserId = TestUserId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            StepAnswers = new Dictionary<string, Dictionary<string, object?>>(),
            SensitiveFieldsByStep = null,
        };
        var finalConfig = new Dictionary<string, string> { ["k"] = "v" };

        var result = ConfigFlowOrchestrator.ComputeFinishSensitiveFieldNames(state, finalConfig);

        result.Should().BeEmpty();
    }

    [Fact]
    public void ComputeFinishSensitiveFieldNames_unions_sensitive_fields_across_steps_and_intersects_with_finalConfig()
    {
        var state = new ConfigFlowState
        {
            FlowId = "x",
            PluginTypeId = "p",
            CurrentStepId = "s2",
            UserId = TestUserId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            StepAnswers = new Dictionary<string, Dictionary<string, object?>>(),
            SensitiveFieldsByStep = new Dictionary<string, HashSet<string>>
            {
                ["step1"] = new(StringComparer.OrdinalIgnoreCase) { "apiKey", "tempToken" },
                ["step2"] = new(StringComparer.OrdinalIgnoreCase) { "refreshToken" },
            },
        };
        var finalConfig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["apiKey"] = "AKIA-abc",
            ["refreshToken"] = "rtok-xyz",
            ["nonSensitive"] = "public-value",
        };

        var result = ConfigFlowOrchestrator.ComputeFinishSensitiveFieldNames(state, finalConfig);

        result.Should().BeEquivalentTo(["apiKey", "refreshToken"]);
        result.Should().NotContain("tempToken",
            "tempToken was sensitive in a step but is NOT in FinalConfig, so it must not be declared sensitive on the instance");
        result.Should().NotContain("nonSensitive",
            "nonSensitive appears in FinalConfig but was never declared Sensitive=true in any step");
    }

    [Fact]
    public void ComputeFinishSensitiveFieldNames_is_case_insensitive_on_field_names()
    {
        var state = new ConfigFlowState
        {
            FlowId = "x",
            PluginTypeId = "p",
            CurrentStepId = "s1",
            UserId = TestUserId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            StepAnswers = new Dictionary<string, Dictionary<string, object?>>(),
            SensitiveFieldsByStep = new Dictionary<string, HashSet<string>>
            {
                ["step1"] = new(StringComparer.OrdinalIgnoreCase) { "ApiKey" },
            },
        };
        var finalConfig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["apikey"] = "value",
        };

        var result = ConfigFlowOrchestrator.ComputeFinishSensitiveFieldNames(state, finalConfig);

        result.Should().NotBeEmpty(
            "case-insensitive matching must align with how IntegrationSettingsStore.SaveInstanceConfigAsync compares keys");
    }

    private sealed class ActionFlowPlugin : IReevePlugin, IInstanceActionFlowProvider
    {
        private readonly TwoStepActionFlow _flow = new();

        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [_flow];

        public InstanceActionContext? LastContext => _flow.LastContext;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class TwoStepActionFlow : IInstanceActionFlow
        {
            public InstanceActionContext? LastContext { get; private set; }

            public string ActionId => "commission";
            public string Label => "Commission a device";

            public ConfigFlowStep StartStep => ConfigFlowStep.Form("a-step1", "Enter code",
                [new PluginConfigField("code", "Code", PluginConfigFieldType.Text, true, false, null, null)]);

            public Task<ConfigFlowResult> SubmitAsync(
                string stepId,
                IReadOnlyDictionary<string, object?> answers,
                InstanceActionContext context,
                CancellationToken cancellationToken)
            {
                LastContext = context;
                if (stepId == "a-step1")
                {
                    var step2 = ConfigFlowStep.InfoMessage("a-step2", "Confirm");
                    return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(step2));
                }
                if (stepId == "a-step2")
                {
                    return Task.FromResult<ConfigFlowResult>(
                        new ConfigFlowResult.Finish(new Dictionary<string, object?>(ActionFinishPayload)));
                }
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Unknown step."));
            }
        }
    }

    private sealed class PlainFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-plain";
        public string DisplayName => "Plain Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
            => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new()));
    }

    private sealed class ActionFlowFactory : IPluginFactory
    {
        public string PluginTypeId => "test-action";
        public string DisplayName => "Action Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task StartActionFlow_returns_action_flow_start_step_and_persists_action_state()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var livePlugin = new ActionFlowPlugin();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(livePlugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);

        var orchestrator = BuildOrchestrator(store, registry, pluginInstanceManager: instanceManager);

        var (flowId, firstStep) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        flowId.Should().NotBeNullOrEmpty();
        firstStep.Id.Should().Be("a-step1");
        store.HasFlow(flowId).Should().BeTrue();

        var state = await store.GetAsync(flowId, CancellationToken.None);
        state!.IsActionFlow.Should().BeTrue();
        state.ActionFlowInstanceId.Should().Be(instanceId);
        state.ActionId.Should().Be("commission");
        state.IsOptionsFlow.Should().BeFalse();
    }

    [Fact]
    public async Task StartActionFlow_throws_when_instance_not_live()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns((IReevePlugin?)null);

        var orchestrator = BuildOrchestrator(store, registry, pluginInstanceManager: instanceManager);

        var act = () => orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task StartActionFlow_throws_when_plugin_not_action_provider()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new PlainFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var plain = Substitute.For<IReevePlugin>();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plain);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);

        var orchestrator = BuildOrchestrator(store, registry, pluginInstanceManager: instanceManager);

        var act = () => orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task StartActionFlow_throws_when_action_id_unknown()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var livePlugin = new ActionFlowPlugin();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(livePlugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);

        var orchestrator = BuildOrchestrator(store, registry, pluginInstanceManager: instanceManager);

        var act = () => orchestrator.StartActionFlowAsync(TestUserId, instanceId, "does-not-exist", CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ActionFlow_submit_dispatches_to_live_plugin_and_finishes_in_place_without_creating_instance()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var livePlugin = new ActionFlowPlugin();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(livePlugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        instanceManager.GetPluginTypeIdAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(factory.PluginTypeId));

        var mgmtService = Substitute.For<IPluginManagementService>();
        var orchestrator = BuildOrchestrator(store, registry, mgmtService, pluginInstanceManager: instanceManager);

        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        var r1 = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1",
            new Dictionary<string, object?> { ["code"] = "1234" }, CancellationToken.None);
        r1.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        ((ConfigFlowSubmitResult.NextStep)r1).Step.Id.Should().Be("a-step2");

        livePlugin.LastContext.Should().NotBeNull();
        livePlugin.LastContext!.PluginInstanceId.Should().Be(instanceId);
        livePlugin.LastContext.ActionId.Should().Be("commission");

        var r2 = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step2",
            new Dictionary<string, object?>(), CancellationToken.None);
        r2.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        ((ConfigFlowSubmitResult.Done)r2).PluginInstanceId.Should().Be(instanceId);

        var actionResult = ((ConfigFlowSubmitResult.Done)r2).ActionResult;
        actionResult.Should().NotBeNull();
        actionResult!["ManualCode"].Should().Be("36246009701");
        actionResult["Description"].Should().Be("Commissioning window is open (discriminator 818).");

        await mgmtService.DidNotReceive().CreateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>());
        await mgmtService.DidNotReceive().UpdateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<UpdatePluginInstanceRequest>(), Arg.Any<CancellationToken>());

        store.HasFlow(flowId).Should().BeFalse();
    }

    internal static readonly Dictionary<string, object?> ActionFinishPayload = new()
    {
        ["Success"] = true,
        ["ManualCode"] = "36246009701",
        ["Description"] = "Commissioning window is open (discriminator 818).",
    };

    private sealed class OneStepFinishActionFlowPlugin : IReevePlugin, IInstanceActionFlowProvider
    {
        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new Flow()];
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Flow : IInstanceActionFlow
        {
            public string ActionId => "commission";
            public string Label => "Commission";
            public ConfigFlowStep StartStep => ConfigFlowStep.Form("a-step1", "Enter code", []);
            public Task<ConfigFlowResult> SubmitAsync(
                string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
                => Task.FromResult<ConfigFlowResult>(
                    new ConfigFlowResult.Finish(new Dictionary<string, object?>(ActionFinishPayload)));
        }
    }

    private sealed class OAuth2StartActionFlowPlugin : IReevePlugin, IInstanceActionFlowProvider
    {
        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new Flow()];
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Flow : IInstanceActionFlow
        {
            public string ActionId => "oauth-commission";
            public string Label => "Commission via OAuth";
            public ConfigFlowStep StartStep => new() { Id = "a-step1", Title = "Connect", Mode = ConfigFlowStepMode.OAuth2 };
            public Task<ConfigFlowResult> SubmitAsync(
                string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
                => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
        }
    }

    [Fact]
    public async Task ActionFlow_Finish_with_null_instance_id_returns_Error_and_never_creates_instance()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var livePlugin = new OneStepFinishActionFlowPlugin();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(livePlugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        instanceManager.GetPlugin(Guid.Empty).Returns(livePlugin);
        instanceManager.GetPluginTypeIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(factory.PluginTypeId));

        var mgmtService = Substitute.For<IPluginManagementService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var orchestrator = BuildOrchestrator(store, registry, mgmtService, auditWriter: auditWriter, pluginInstanceManager: instanceManager);

        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        var state = await store.GetAsync(flowId, CancellationToken.None);
        store.Replace(state! with { ActionFlowInstanceId = null });

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();

        await mgmtService.DidNotReceive().CreateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>());
        await mgmtService.DidNotReceive().UpdateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<UpdatePluginInstanceRequest>(), Arg.Any<CancellationToken>());

        await auditWriter.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "pluginactionflow.crashed"
                && AuditMetadataReader.Reason(e) == "action-flow-missing-instance-id"),
            Arg.Any<CancellationToken>());
        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task ActionFlow_submit_after_plugin_disappears_returns_Error_cleans_up_and_audits_crash()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var livePlugin = new ActionFlowPlugin();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(livePlugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        instanceManager.GetPluginTypeIdAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(factory.PluginTypeId));

        var mgmtService = Substitute.For<IPluginManagementService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var orchestrator = BuildOrchestrator(store, registry, mgmtService, auditWriter: auditWriter, pluginInstanceManager: instanceManager);

        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        var r1 = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1",
            new Dictionary<string, object?> { ["code"] = "1234" }, CancellationToken.None);
        r1.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();

        instanceManager.GetPlugin(instanceId).Returns((IReevePlugin?)null);

        var r2 = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step2",
            new Dictionary<string, object?>(), CancellationToken.None);

        r2.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        ((ConfigFlowSubmitResult.Error)r2).Message.Should().Contain("no longer available");

        store.HasFlow(flowId).Should().BeFalse();
        await auditWriter.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "pluginactionflow.crashed"),
            Arg.Any<CancellationToken>());
        await mgmtService.DidNotReceive().CreateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>());
    }

    [Fact]
    public async Task StartActionFlow_throws_for_missing_instance_via_management_service()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();

        var mgmtService = Substitute.For<IPluginManagementService>();
        mgmtService.GetInstanceAsync(TestUserId, instanceId, Arg.Any<CancellationToken>())
            .Returns<Task<PluginInstanceResponse>>(_ => throw new PluginInstanceNotFoundException(instanceId));

        var orchestrator = BuildOrchestrator(store, registry, mgmtService);

        var act = () => orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        await act.Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task StartActionFlow_rejects_oauth2_start_step()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var livePlugin = new OAuth2StartActionFlowPlugin();

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(livePlugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);

        var orchestrator = BuildOrchestrator(store, registry, pluginInstanceManager: instanceManager);

        var act = () => orchestrator.StartActionFlowAsync(TestUserId, instanceId, "oauth-commission", CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*OAuth2*");
    }

    private const string SecretReference = "ref:vault:spotify/client#secret";
    private const string ResolvedLiteral = "resolved-client-secret-literal";

    private static IReadOnlyDictionary<string, object?> HttpAnswers(string answersJson) =>
        JsonSerializer.Deserialize<ConfigFlowSubmitRequest>(
            "{\"stepId\":\"credentials\",\"answers\":" + answersJson + "}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Answers;

    private static Reeve.Application.Secrets.ISecretResolver ResolverReturningLiteral()
    {
        var resolver = Substitute.For<Reeve.Application.Secrets.ISecretResolver>();
        resolver.ResolveAsync("vault:spotify/client#secret", Arg.Any<CancellationToken>())
            .Returns(new Reeve.Application.Secrets.SecretValue(ResolvedLiteral));
        return resolver;
    }

    private static string StoredOAuthState(IConnectionMultiplexer redis) =>
        redis.GetDatabase().ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDatabase.StringSetAsync))
            .Select(call => call.GetArguments()[1]?.ToString())
            .First(value => value?.Contains("flowId", StringComparison.Ordinal) == true)!;

    [Fact]
    public async Task A_reference_submitted_as_the_client_secret_over_HTTP_reaches_the_OAuth_state_resolved()
    {
        var factory = new CredentialsThenOAuth2PluginFactory("clientSecret");
        var redis = Substitute.For<IConnectionMultiplexer>();
        var authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), redis: redis,
            secretResolver: ResolverReturningLiteral(), authorization: authorization);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var answers = HttpAnswers($$"""{"clientId":"cid","clientSecret":"{{SecretReference}}"}""");
        answers["clientSecret"].Should().BeOfType<JsonElement>();

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "credentials", answers, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.NextStep>().Which.Step.Mode.Should().Be(ConfigFlowStepMode.OAuth2);
        var state = StoredOAuthState(redis);
        state.Should().Contain(ResolvedLiteral);
        state.Should().NotContain(SecretReference);
        await authorization.Received(1).EnsurePermissionAsync(TestUserId,
            Reeve.Domain.Permissions.PermissionCodes.SecretsBind, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reference_submitted_in_an_earlier_step_is_accepted_after_the_Redis_round_trip()
    {
        var factory = new CredentialsThenOAuth2PluginFactory("clientSecret", viaInfoStep: true);
        var redis = Substitute.For<IConnectionMultiplexer>();
        var store = new InMemoryConfigFlowStore();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), redis: redis, secretResolver: ResolverReturningLiteral());
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "credentials",
            HttpAnswers($$"""{"clientId":"cid","clientSecret":"{{SecretReference}}"}"""), CancellationToken.None);
        store.RoundTrip(flowId);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "confirm",
            new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.NextStep>().Which.Step.Mode.Should().Be(ConfigFlowStepMode.OAuth2);
        StoredOAuthState(redis).Should().Contain(ResolvedLiteral);
    }

    [Theory]
    [InlineData(Reeve.Application.Secrets.SecretProviderFailureKind.Forbidden, typeof(ArgumentException))]
    [InlineData(Reeve.Application.Secrets.SecretProviderFailureKind.NotFound, typeof(ArgumentException))]
    [InlineData(Reeve.Application.Secrets.SecretProviderFailureKind.UnknownProvider, typeof(ArgumentException))]
    [InlineData(Reeve.Application.Secrets.SecretProviderFailureKind.Unavailable, typeof(Reeve.Application.Secrets.SecretProviderException))]
    public async Task A_client_secret_reference_the_provider_refuses_fails_without_naming_the_path(
        Reeve.Application.Secrets.SecretProviderFailureKind kind, Type expected)
    {
        var factory = new CredentialsThenOAuth2PluginFactory("clientSecret");
        var resolver = Substitute.For<Reeve.Application.Secrets.ISecretResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Reeve.Application.Secrets.SecretValue>(
                new Reeve.Application.Secrets.SecretProviderException(kind, "Path 'spotify/client' at 'vault:spotify/client' was refused.")));
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), secretResolver: resolver);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var act = async () => await orchestrator.SubmitAsync(TestUserId, flowId, "credentials",
            HttpAnswers($$"""{"clientId":"cid","clientSecret":"{{SecretReference}}"}"""), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        thrown.Should().BeAssignableTo(expected);
        thrown.ToString().Should().NotContain("spotify/client");
    }

    [Fact]
    public async Task A_reference_in_a_field_that_is_not_secret_bearing_is_refused_before_any_provider_read()
    {
        var factory = new CredentialsThenOAuth2PluginFactory("clientId");
        var resolver = ResolverReturningLiteral();
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), secretResolver: resolver);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var act = async () => await orchestrator.SubmitAsync(TestUserId, flowId, "credentials",
            HttpAnswers($$"""{"clientId":"{{SecretReference}}","clientSecret":"literal"}"""), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default);
    }

    [Fact]
    public async Task A_reference_without_the_bind_permission_is_refused_before_any_provider_read()
    {
        var factory = new CredentialsThenOAuth2PluginFactory("clientSecret");
        var resolver = ResolverReturningLiteral();
        var authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authorization.EnsurePermissionAsync(TestUserId, Reeve.Domain.Permissions.PermissionCodes.SecretsBind, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory),
            secretResolver: resolver, authorization: authorization);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var act = async () => await orchestrator.SubmitAsync(TestUserId, flowId, "credentials",
            HttpAnswers($$"""{"clientId":"cid","clientSecret":"{{SecretReference}}"}"""), CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default);
    }

    [Theory]
    [InlineData("provider.example", false)]
    [InlineData("other.example", true)]
    [InlineData("", true)]
    public async Task An_oauth2_step_is_refused_when_the_plugin_does_not_request_the_token_endpoint_host(string requested, bool refused)
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new OAuth2BackNavPluginFactory(requested.Length == 0 ? [] : [requested]);
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory),
            oauthEgress: Reeve.Infrastructure.Tests.Plugins.OAuth.PluginOAuthEgressTests.Egress(_ => []));
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var submit = () => orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["name"] = "x" }, CancellationToken.None);

        if (refused)
            (await submit.Should().ThrowAsync<Reeve.Infrastructure.Plugins.OAuth.PluginOAuthDefinitionRejectedException>())
                .Which.Reason.Should().Be(Reeve.Infrastructure.Plugins.OAuth.PluginOAuthDefinitionRejectedException.TokenEndpointNotGranted);
        else
            (await submit()).Should().BeOfType<ConfigFlowSubmitResult.NextStep>()
                .Which.Step.Mode.Should().Be(ConfigFlowStepMode.OAuth2);
    }

    [Fact]
    public async Task Back_nav_out_of_oauth2_step_restores_mode_and_next_submit_is_not_poll()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new OAuth2BackNavPluginFactory();
        var registry = BuildRegistry(factory);
        var orchestrator = BuildOrchestrator(store, registry);

        var (flowId, firstStep) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        firstStep.Id.Should().Be("step1");
        firstStep.Mode.Should().Be(ConfigFlowStepMode.Form);

        var forward = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["name"] = "x" }, CancellationToken.None);
        forward.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        ((ConfigFlowSubmitResult.NextStep)forward).Step.Id.Should().Be("oauth-step");
        ((ConfigFlowSubmitResult.NextStep)forward).Step.Mode.Should().Be(ConfigFlowStepMode.OAuth2);

        var midState = await store.GetAsync(flowId, CancellationToken.None);
        midState!.CurrentStepId.Should().Be("oauth-step");
        midState.CurrentStepMode.Should().Be(ConfigFlowStepMode.OAuth2.ToString());
        factory.Step1SubmitCount.Should().Be(1);

        var back = await orchestrator.SubmitAsync(TestUserId, flowId, "step1",
            new Dictionary<string, object?> { ["name"] = "x" }, CancellationToken.None);

        back.Should().NotBeOfType<ConfigFlowSubmitResult.Poll>(
            "back-navigating out of an OAuth2 step must restore the target step's mode so the flow does not wedge in an infinite Poll loop");
        back.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        ((ConfigFlowSubmitResult.NextStep)back).Step.Id.Should().Be("oauth-step");
        factory.Step1SubmitCount.Should().Be(2,
            "the plugin's step1 handler must run again on the back-nav — pre-fix the OAuth2 gate short-circuited to Poll without ever calling the plugin");
    }

    [Fact]
    public async Task Every_kind_of_flow_is_owned_by_the_process_that_started_it()
    {
        var store = new InMemoryConfigFlowStore();
        var configFactory = new TwoStepPluginFactory();
        var actionFactory = new ActionFlowFactory();
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
            {
                [configFactory.PluginTypeId] = configFactory,
                [actionFactory.PluginTypeId] = actionFactory,
            },
            new DiscoveryMatcherIndex([]));
        var optionsInstanceId = Guid.NewGuid();
        var actionInstanceId = Guid.NewGuid();
        var mgmtService = Substitute.For<IPluginManagementService>();
        mgmtService.GetInstanceAsync(TestUserId, optionsInstanceId, Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceResponse(optionsInstanceId, configFactory.PluginTypeId, configFactory.DisplayName,
                "Existing", true, "Healthy", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(actionInstanceId).Returns(new ActionFlowPlugin());
        instanceManager.GetPluginTypeId(actionInstanceId).Returns(actionFactory.PluginTypeId);
        var here = new Reeve.Application.Abstractions.ReplicaProcess("here", Guid.NewGuid());
        var relay = Substitute.For<Reeve.Application.Abstractions.IReplicaRequestRelay>();
        relay.Local.Returns(here);
        var orchestrator = BuildOrchestrator(store, registry, mgmtService, pluginInstanceManager: instanceManager, replicaRelay: relay);

        var (configFlow, _) = await orchestrator.StartAsync(TestUserId, configFactory.PluginTypeId, CancellationToken.None);
        var (optionsFlow, _) = await orchestrator.StartOptionsFlowAsync(TestUserId, optionsInstanceId, CancellationToken.None);
        var (actionFlow, _) = await orchestrator.StartActionFlowAsync(TestUserId, actionInstanceId, "commission", CancellationToken.None);

        foreach (var flowId in new[] { configFlow, optionsFlow, actionFlow })
        {
            (await orchestrator.GetPlacementAsync(TestUserId, flowId, CancellationToken.None)).Owner.Should().Be(here,
                "every submit of the flow must reach the process that holds the plugin's work for it");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_flow_is_placed_to_roam_exactly_when_its_type_runs_in_a_pool(bool pooled)
    {
        var store = new InMemoryConfigFlowStore();
        var configFactory = new TwoStepPluginFactory();
        var registry = BuildRegistry(configFactory);
        var flows = Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>();
        flows.IsPooled(configFactory.PluginTypeId).Returns(pooled);
        flows.ConfigStartAsync(configFactory.PluginTypeId, Arg.Any<IPluginFactory>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Reeve.Infrastructure.Plugins.Flows.FlowAnswer<ConfigFlowStep>.Found(ConfigFlowStep.InfoMessage("first", "First")));
        var orchestrator = BuildOrchestrator(store, registry, pluginFlows: flows);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, configFactory.PluginTypeId, CancellationToken.None);

        var placement = await orchestrator.GetPlacementAsync(TestUserId, flowId, CancellationToken.None);

        placement.Roaming.Should().Be(pooled);
    }

    [Fact]
    public async Task Options_flow_redacts_a_live_schema_secret_missing_from_the_archive_field_list()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new SensitiveOptionsFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var management = Substitute.For<IPluginManagementService>();
        management.GetInstanceAsync(TestUserId, instanceId, Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceResponse(instanceId, factory.PluginTypeId, factory.DisplayName,
                "Imported", true, "Healthy", null, null, DateTimeOffset.UtcNow,
                new Dictionary<string, string>()));
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"options-sensitive-union-{Guid.NewGuid():N}").Options);
        var instance = new PluginInstance(instanceId, factory.PluginTypeId, "Imported", true, DateTimeOffset.UtcNow);
        instance.SetSensitiveFieldNamesJson("[\"ApiToken\"]", DateTimeOffset.UtcNow);
        db.PluginInstances.Add(instance);
        await db.SaveChangesAsync();
        var settings = Substitute.For<IInstanceConfigReader>();
        settings.GetInstanceConfigForEditAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new InstanceConfigReadResult(new Dictionary<string, string> { ["Password"] = "schema-secret" },
                new HashSet<string>(), new HashSet<string>()));
        var orchestrator = BuildOrchestrator(store, registry, management, database: db, instanceSettings: settings);

        var (flowId, _) = await orchestrator.StartOptionsFlowAsync(TestUserId, instanceId, CancellationToken.None);
        var state = await store.GetAsync(flowId, CancellationToken.None);
        var priorAnswers = (Dictionary<string, object?>)state!.StepAnswers[
            OptionsFlow.PriorAnswersKey];

        priorAnswers["Password"].Should().Be(OptionsFlow.RedactedValue);
    }

    [Fact]
    public void Going_back_in_an_options_flow_keeps_the_instance_configuration_entry()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new ConfigFlowState
        {
            FlowId = "flow",
            PluginTypeId = "test.plugin",
            CurrentStepId = "step2",
            UserId = TestUserId,
            CreatedAtUtc = now,
            IsOptionsFlow = true,
            StepAnswers = new Dictionary<string, Dictionary<string, object?>>
            {
                [OptionsFlow.PriorAnswersKey] = new() { ["Host"] = "old-host" },
                ["step1"] = new() { ["Host"] = "new-host" },
            },
            StepHistory =
            [
                new StepNavigationEntry { StepId = "step1", AllowBack = true, EnteredAtUtc = now },
                new StepNavigationEntry { StepId = "step2", AllowBack = true, EnteredAtUtc = now },
            ],
        };

        var rewound = ConfigFlowOrchestrator.EnforceStepNavigation(state, "step1");

        rewound.StepAnswers.Should().NotContainKey("step1");
        rewound.StepAnswers[OptionsFlow.PriorAnswersKey].Should().Contain("Host", "old-host");
    }

    [Fact]
    public async Task A_placement_is_refused_to_another_user_as_a_submit_is()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory));
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var act = () => orchestrator.GetPlacementAsync(Guid.NewGuid(), flowId, CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowAccessDeniedException>();
    }

    [Fact]
    public async Task A_flow_adopted_from_its_stopped_owner_runs_its_submits_on_the_adopter()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var gone = new Reeve.Application.Abstractions.ReplicaProcess("gone", Guid.NewGuid());
        var (flowId, _) = await BuildOrchestrator(store, BuildRegistry(factory), replicaRelay: RelayAt(gone))
            .StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var here = new Reeve.Application.Abstractions.ReplicaProcess("here", Guid.NewGuid());
        var adopter = BuildOrchestrator(store, BuildRegistry(factory), replicaRelay: RelayAt(here));

        (await adopter.TryAdoptAsync(flowId, gone, CancellationToken.None)).Should().BeTrue();

        (await adopter.GetPlacementAsync(TestUserId, flowId, CancellationToken.None)).Owner.Should().Be(here);
    }

    [Fact]
    public async Task A_flow_gone_before_it_is_adopted_runs_here_to_answer_that_it_expired()
    {
        var adopter = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(new TwoStepPluginFactory()),
            replicaRelay: RelayAt(new Reeve.Application.Abstractions.ReplicaProcess("here", Guid.NewGuid())));

        (await adopter.TryAdoptAsync("no-such-flow", null, CancellationToken.None)).Should().BeTrue(
            "the submit that follows answers 410 here rather than asking the caller to retry forever");
    }

    [Fact]
    public async Task A_flow_another_process_adopted_first_is_not_taken_from_it()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var gone = new Reeve.Application.Abstractions.ReplicaProcess("gone", Guid.NewGuid());
        var first = new Reeve.Application.Abstractions.ReplicaProcess("first", Guid.NewGuid());
        var (flowId, _) = await BuildOrchestrator(store, BuildRegistry(factory), replicaRelay: RelayAt(gone))
            .StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        (await BuildOrchestrator(store, BuildRegistry(factory), replicaRelay: RelayAt(first))
            .TryAdoptAsync(flowId, gone, CancellationToken.None)).Should().BeTrue();
        var late = BuildOrchestrator(store, BuildRegistry(factory),
            replicaRelay: RelayAt(new Reeve.Application.Abstractions.ReplicaProcess("late", Guid.NewGuid())));

        (await late.TryAdoptAsync(flowId, gone, CancellationToken.None)).Should().BeFalse(
            "the flow's owner is no longer the one this process found gone");

        (await late.GetPlacementAsync(TestUserId, flowId, CancellationToken.None)).Owner.Should().Be(first);
    }

    private static Reeve.Application.Abstractions.IReplicaRequestRelay RelayAt(Reeve.Application.Abstractions.ReplicaProcess process)
    {
        var relay = Substitute.For<Reeve.Application.Abstractions.IReplicaRequestRelay>();
        relay.Local.Returns(process);
        return relay;
    }

    [Fact]
    public async Task A_submit_its_caller_abandons_keeps_the_flow_for_the_next_submit()
    {
        foreach (IConfigFlowFactory factory in new IConfigFlowFactory[] { new HangingPluginFactory(), new NonCooperativeHangingPluginFactory(), new ThrowsOnCancelPluginFactory() })
        {
            var store = new InMemoryConfigFlowStore();
            var clock = new TimerCountingTimeProvider();
            var orchestrator = BuildOrchestrator(store, BuildRegistry((IPluginFactory)factory), submitClock: clock);
            var (flowId, _) = await orchestrator.StartAsync(TestUserId, ((IPluginFactory)factory).PluginTypeId, CancellationToken.None);
            using var callerGone = new CancellationTokenSource();

            var submitting = orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), callerGone.Token);
            await clock.WaitForTimersAsync(2);
            await callerGone.CancelAsync();
            var submit = () => submitting.WaitAsync(TimeSpan.FromSeconds(30));

            await submit.Should().ThrowAsync<OperationCanceledException>("a caller that gave up is not a plugin that crashed");
            store.HasFlow(flowId).Should().BeTrue($"{factory.GetType().Name}: the flow outlives an abandoned submit");
        }
    }

    [Fact]
    public async Task An_action_flow_submit_its_caller_abandons_keeps_the_flow_for_the_next_submit()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(new HangingActionFlowPlugin());
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), pluginInstanceManager: instanceManager);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        using var callerGone = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var submit = () => orchestrator.SubmitAsync(TestUserId, flowId, "a-step1", new Dictionary<string, object?>(), callerGone.Token);

        await submit.Should().ThrowAsync<OperationCanceledException>("a caller that gave up is not a plugin that crashed");
        store.HasFlow(flowId).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_oauth_step_submit_that_does_not_complete_leaves_the_tokens_for_the_next_submit(bool savingFailsInsteadOfCallerGivingUp)
    {
        var parked = new Dictionary<string, RedisValue>();
        var db = Substitute.For<IDatabase>();
        db.StringGetDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci => parked.Remove((string)ci.Arg<RedisKey>()!, out var value) ? value : RedisValue.Null);
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        var dataProtection = new ServiceCollection().AddDataProtection().Services.BuildServiceProvider()
            .GetRequiredService<IDataProtectionProvider>();
        var factory = new HangingOAuth2PluginFactory();
        var store = new InMemoryConfigFlowStore();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), redis: redis, dataProtection: dataProtection);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
        var pendingKey = OAuthStepHandler.BuildPendingTokensKey(flowId, "oauth-step");
        var protector = dataProtection.CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);
        parked[pendingKey] = System.Text.Json.JsonSerializer.Serialize(
            new PendingOAuthTokens(protector.Protect("access"), null, DateTimeOffset.UtcNow.AddHours(1), "read"),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var callerGone = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        factory.Hang = !savingFailsInsteadOfCallerGivingUp;
        store.FailNextSave = savingFailsInsteadOfCallerGivingUp;

        var incomplete = () => orchestrator.SubmitAsync(TestUserId, flowId, "oauth-step", new Dictionary<string, object?>(), callerGone.Token);
        await incomplete.Should().ThrowAsync<Exception>();
        foreach (var call in db.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IDatabase.StringSetAsync)))
        {
            if ((string?)(RedisKey)call.GetArguments()[0]! == pendingKey)
                parked[pendingKey] = (RedisValue)call.GetArguments()[1]!;
        }
        factory.Hang = false;
        var next = await orchestrator.SubmitAsync(TestUserId, flowId, "oauth-step", new Dictionary<string, object?>(), CancellationToken.None);

        next.Should().BeOfType<ConfigFlowSubmitResult.NextStep>("the popup already ran; a second one is not needed");
        factory.ReceivedAccessToken.Should().Be("access");
    }

    private sealed class ThrowsOnCancelPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-throws-on-cancel";
        public string DisplayName => "Throws On Cancel Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public async Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("the connection was closed");
            }
            return new ConfigFlowResult.Error("unreachable");
        }
    }

    private sealed class HangingActionFlowPlugin : IReevePlugin, IInstanceActionFlowProvider
    {
        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new HangingActionFlow()];

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class HangingActionFlow : IInstanceActionFlow
        {
            public string ActionId => "commission";
            public string Label => "Commission a device";
            public ConfigFlowStep StartStep => ConfigFlowStep.Form("a-step1", "Enter code", []);

            public async Task<ConfigFlowResult> SubmitAsync(
                string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new ConfigFlowResult.Error("unreachable");
            }
        }
    }

    private sealed class HangingOAuth2PluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public bool Hang { get; set; } = true;

        public Func<Task>? FinishAfter { get; set; }

        public string? ReceivedAccessToken { get; private set; }

        public string PluginTypeId => "test-oauth2-hanging";
        public string DisplayName => "OAuth2 Hanging Plugin";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public async Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
        {
            if (stepId == "step1")
            {
                var definition = new OAuth2StepDefinition(
                    new Uri("https://provider.example/authorize"), new Uri("https://provider.example/token"),
                    "client-id", "client-secret", ["read"]);
                return new ConfigFlowResult.NextStep(ConfigFlowStep.OAuth2("oauth-step", "Connect", definition));
            }

            if (Hang)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (FinishAfter is { } finishAfter)
            {
                await finishAfter();
                return new ConfigFlowResult.Finish(new Dictionary<string, object?>());
            }

            ReceivedAccessToken = context.OAuth?.AccessToken;
            return new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("done", "Connected"));
        }
    }

    public enum TypeHere { Loaded, StillLoading, NotRunnableHere, NotInstalled }

    private sealed class LaggingTypeResolver(PluginRegistry registry) : IInstalledPluginTypeResolver
    {
        public TypeHere State { get; set; } = TypeHere.Loaded;

        public TimeSpan CatchUpTimeout => TimeSpan.FromSeconds(20);

        public Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken) => State switch
        {
            TypeHere.Loaded => Task.FromResult(registry.Find(pluginTypeId)!),
            TypeHere.StillLoading => Task.FromException<IPluginFactory>(new PluginTypeNotLoadedException(pluginTypeId)),
            TypeHere.NotRunnableHere => Task.FromException<IPluginFactory>(new PluginTypeNotRunnableHereException(pluginTypeId)),
            _ => Task.FromException<IPluginFactory>(new PluginTypeNotFoundException(pluginTypeId)),
        };
    }

    [Fact]
    public async Task Starting_a_flow_for_an_installed_type_with_no_flow_factory_is_a_client_error()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var resolver = new LaggingTypeResolver(registry) { State = TypeHere.NotInstalled };
        var orchestrator = BuildOrchestrator(store, registry, typeResolver: resolver);

        var start = () => orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await start.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(TypeHere.StillLoading)]
    [InlineData(TypeHere.NotRunnableHere)]
    public async Task A_submit_where_the_type_is_not_loaded_keeps_the_flow_and_runs_once_it_has_loaded(TypeHere notLoaded)
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var resolver = new LaggingTypeResolver(registry);
        var audit = Substitute.For<IAuditWriter>();
        var orchestrator = BuildOrchestrator(store, registry, auditWriter: audit, typeResolver: resolver);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var answers = new Dictionary<string, object?> { ["name"] = "x" };

        resolver.State = notLoaded;
        var whileLoading = () => orchestrator.SubmitAsync(TestUserId, flowId, "step1", answers, CancellationToken.None);

        await whileLoading.Should().ThrowAsync<PluginTypeNotLoadedException>();
        store.HasFlow(flowId).Should().BeTrue("a type still loading here is not a type that is gone");
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.configflow.crashed"), Arg.Any<CancellationToken>());

        resolver.State = TypeHere.Loaded;
        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1", answers, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.NextStep>()
            .Which.Step.Id.Should().Be("step2", "the retried submit runs the step the refused one did not");
    }

    [Fact]
    public async Task A_submit_for_a_type_that_is_no_longer_installed_ends_the_flow()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var resolver = new LaggingTypeResolver(registry);
        var orchestrator = BuildOrchestrator(store, registry, typeResolver: resolver);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        resolver.State = TypeHere.NotInstalled;
        var result = await orchestrator.SubmitAsync(
            TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task Starting_a_flow_where_its_type_is_still_loading_is_refused_as_not_loaded_yet()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var resolver = new LaggingTypeResolver(registry) { State = TypeHere.StillLoading };
        var instanceId = Guid.NewGuid();
        var mgmtService = Substitute.For<IPluginManagementService>();
        mgmtService.GetInstanceAsync(TestUserId, instanceId, Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceResponse(instanceId, factory.PluginTypeId, factory.DisplayName,
                "Existing", true, "Healthy", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        var orchestrator = BuildOrchestrator(store, registry, mgmtService, typeResolver: resolver);

        var start = () => orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var startOptions = () => orchestrator.StartOptionsFlowAsync(TestUserId, instanceId, CancellationToken.None);

        await start.Should().ThrowAsync<PluginTypeNotLoadedException>("a 400 'not found' would be a false answer");
        await startOptions.Should().ThrowAsync<PluginTypeNotLoadedException>();
    }

    [Fact]
    public async Task A_forwarded_submit_waits_for_the_owner_to_load_the_type_as_well_as_for_the_step()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var resolver = new LaggingTypeResolver(registry);
        var orchestrator = BuildOrchestrator(store, registry, submitTimeoutMs: 30_000, typeResolver: resolver);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var placement = await orchestrator.GetPlacementAsync(TestUserId, flowId, CancellationToken.None);

        var longestStep = TimeSpan.FromMilliseconds(new ConfigFlowOptions().PollingSubmitTimeoutMs);
        placement.SubmitTimeout.Should().BeGreaterThanOrEqualTo(longestStep + resolver.CatchUpTimeout);
    }

    [Theory]
    [InlineData(TypeHere.StillLoading)]
    [InlineData(TypeHere.NotRunnableHere)]
    public async Task A_replica_that_has_not_loaded_the_type_does_not_take_over_the_flow_and_does_once_it_has(TypeHere notLoaded)
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var gone = new Reeve.Application.Abstractions.ReplicaProcess("gone", Guid.NewGuid());
        var (flowId, _) = await BuildOrchestrator(store, registry, replicaRelay: RelayAt(gone))
            .StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var here = new Reeve.Application.Abstractions.ReplicaProcess("here", Guid.NewGuid());
        var resolver = new LaggingTypeResolver(registry) { State = notLoaded };
        var adopter = BuildOrchestrator(store, registry, replicaRelay: RelayAt(here), typeResolver: resolver);

        var whileLoading = () => adopter.TryAdoptAsync(flowId, gone, CancellationToken.None);

        await whileLoading.Should().ThrowAsync<PluginTypeNotLoadedException>();
        (await adopter.GetPlacementAsync(TestUserId, flowId, CancellationToken.None)).Owner.Should().Be(gone,
            "a replica that cannot run the flow must leave it for one that can");

        resolver.State = TypeHere.Loaded;
        (await adopter.TryAdoptAsync(flowId, gone, CancellationToken.None)).Should().BeTrue();
        (await adopter.GetPlacementAsync(TestUserId, flowId, CancellationToken.None)).Owner.Should().Be(here);
    }

    private sealed class GatedTypeResolver(PluginRegistry registry) : IInstalledPluginTypeResolver
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan CatchUpTimeout => TimeSpan.FromSeconds(20);

        public Task Started => started.Task;

        public void Release() => release.TrySetResult();

        public async Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await release.Task;
            return registry.Find(pluginTypeId)!;
        }
    }

    [Fact]
    public async Task A_replica_that_begins_to_stop_while_the_type_resolve_is_in_progress_does_not_adopt_the_flow()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var registry = BuildRegistry(factory);
        var gone = new Reeve.Application.Abstractions.ReplicaProcess("gone", Guid.NewGuid());
        var (flowId, _) = await BuildOrchestrator(store, registry, replicaRelay: RelayAt(gone))
            .StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var here = new Reeve.Application.Abstractions.ReplicaProcess("here", Guid.NewGuid());
        var relay = RelayAt(here);
        var stopping = false;
        relay.IsStopping.Returns(_ => stopping);
        var resolver = new GatedTypeResolver(registry);
        var adopter = BuildOrchestrator(store, registry, replicaRelay: relay, typeResolver: resolver);

        var adopt = adopter.TryAdoptAsync(flowId, gone, CancellationToken.None);
        await resolver.Started;
        stopping = true;
        resolver.Release();

        (await adopt).Should().BeFalse("a replica that began to stop while resolving the type must not pin the flow to itself");
        (await adopter.GetPlacementAsync(TestUserId, flowId, CancellationToken.None)).Owner.Should().Be(gone,
            "ownership must stay where it was until a replica that is not stopping adopts it");
    }

    [Fact]
    public async Task An_action_flow_is_taken_over_without_waiting_for_a_type_it_never_resolves()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ActionFlowFactory();
        var registry = BuildRegistry(factory);
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(new ActionFlowPlugin());
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var gone = new Reeve.Application.Abstractions.ReplicaProcess("gone", Guid.NewGuid());
        var (flowId, _) = await BuildOrchestrator(store, registry, pluginInstanceManager: instanceManager, replicaRelay: RelayAt(gone))
            .StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        var resolver = new LaggingTypeResolver(registry) { State = TypeHere.StillLoading };
        var adopter = BuildOrchestrator(store, registry, pluginInstanceManager: instanceManager,
            replicaRelay: RelayAt(new Reeve.Application.Abstractions.ReplicaProcess("here", Guid.NewGuid())), typeResolver: resolver);
        var longestStep = TimeSpan.FromMilliseconds(new ConfigFlowOptions().PollingSubmitTimeoutMs);

        (await adopter.TryAdoptAsync(flowId, gone, CancellationToken.None)).Should().BeTrue();
        (await adopter.GetPlacementAsync(TestUserId, flowId, CancellationToken.None)).SubmitTimeout
            .Should().BeLessThan(longestStep + resolver.CatchUpTimeout, "an action flow's owner never waits for a type to load");
    }

    private static (IPluginHostServicesFactory Factory, IPluginHostServices Host) DisposableHostServices()
    {
        var host = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(host);
        return (factory, host);
    }

    private static (IPluginHostServicesFactory Factory, List<PluginHostServicesContext> Contexts) CapturingHostServices()
    {
        var contexts = new List<PluginHostServicesContext>();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Do<PluginHostServicesContext>(contexts.Add), Arg.Any<CancellationToken>())
            .Returns(Substitute.For<IPluginHostServices, IAsyncDisposable>());
        return (factory, contexts);
    }

    [Fact]
    public async Task The_host_services_of_a_config_flow_of_a_new_instance_say_its_pending_id_is_no_plugin_instance()
    {
        var (hostServicesFactory, contexts) = CapturingHostServices();
        var plugin = new ScriptedFactory((_, _) =>
            Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("step2", "Next"))));
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(plugin), hostServicesFactory: hostServicesFactory);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, plugin.PluginTypeId, CancellationToken.None);

        await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        var context = contexts.Should().ContainSingle().Subject;
        context.Flow.Should().Be(PluginHostServicesFlow.ConfigFlow);
        context.PluginTypeId.Should().Be(plugin.PluginTypeId);
        context.PluginInstanceId.Should().BeNull("the pending id of a new instance is no row of plugin_instances");
    }

    [Fact]
    public async Task The_host_services_of_an_action_flow_say_its_id_is_the_plugin_instance()
    {
        var (hostServicesFactory, contexts) = CapturingHostServices();
        var plugin = new ScriptedActionPlugin(_ =>
            Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("a-step2", "Next"))));
        var store = new InMemoryConfigFlowStore();
        var (orchestrator, flowId) = await StartActionFlowWithAsync(plugin, hostServicesFactory, store: store);
        var instanceId = (await store.GetAsync(flowId, CancellationToken.None))!.ActionFlowInstanceId;

        await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1", new Dictionary<string, object?>(), CancellationToken.None);

        var context = contexts.Should().ContainSingle().Subject;
        instanceId.Should().NotBeNull();
        context.PluginInstanceId.Should().Be(instanceId);
    }

    [Fact]
    public async Task The_host_services_of_an_action_flow_state_without_an_instance_say_no_instance()
    {
        var (hostServicesFactory, contexts) = CapturingHostServices();
        var plugin = new ScriptedActionPlugin(_ =>
            Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("a-step2", "Next"))));
        var store = new InMemoryConfigFlowStore();
        var (orchestrator, flowId) = await StartActionFlowWithAsync(plugin, hostServicesFactory, store: store);
        store.Replace((await store.GetAsync(flowId, CancellationToken.None))! with { ActionFlowInstanceId = null });

        await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1", new Dictionary<string, object?>(), CancellationToken.None);

        var context = contexts.Should().ContainSingle().Subject;
        context.PluginInstanceId.Should().BeNull("an empty id must never be attributed as an instance");
    }

    private static int Disposals(IPluginHostServices host) =>
        host.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IAsyncDisposable.DisposeAsync));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        try { await Spin.UntilAsync(condition); }
        catch (TimeoutException) { }
    }

    private sealed class ScriptedFactory(Func<ConfigFlowContext, CancellationToken, Task<ConfigFlowResult>> submit)
        : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-scripted";
        public string DisplayName => "Scripted";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
            => submit(context, ct);
    }

    private sealed class ScriptedActionPlugin(Func<InstanceActionContext, Task<ConfigFlowResult>> submit)
        : IReevePlugin, IInstanceActionFlowProvider
    {
        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new Flow(submit)];

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Flow(Func<InstanceActionContext, Task<ConfigFlowResult>> submit) : IInstanceActionFlow
        {
            public string ActionId => "commission";
            public string Label => "Commission a device";
            public ConfigFlowStep StartStep => ConfigFlowStep.Form("a-step1", "Enter code", []);

            public Task<ConfigFlowResult> SubmitAsync(
                string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
                => submit(context);
        }
    }

    private static async Task<(ConfigFlowOrchestrator Orchestrator, string FlowId)> StartActionFlowWithAsync(
        ScriptedActionPlugin plugin, IPluginHostServicesFactory hostServicesFactory, int submitTimeoutMs = 30_000,
        InMemoryConfigFlowStore? store = null)
    {
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        instanceManager.GetPluginTypeIdAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(factory.PluginTypeId));
        var orchestrator = BuildOrchestrator(store ?? new InMemoryConfigFlowStore(), BuildRegistry(factory),
            pluginInstanceManager: instanceManager, hostServicesFactory: hostServicesFactory, submitTimeoutMs: submitTimeoutMs);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        return (orchestrator, flowId);
    }

    [Fact]
    public async Task A_config_flow_submit_releases_its_host_services_after_the_plugin_returns()
    {
        var (hostServicesFactory, host) = DisposableHostServices();
        var disposalsWhilePluginRan = -1;
        var plugin = new ScriptedFactory((context, _) =>
        {
            disposalsWhilePluginRan = Disposals(context.HostServices);
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("step2", "Next")));
        });
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(plugin), hostServicesFactory: hostServicesFactory);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, plugin.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        disposalsWhilePluginRan.Should().Be(0, "the plugin uses the facade until it returns");
        Disposals(host).Should().Be(1);
    }

    [Fact]
    public async Task A_config_flow_submit_releases_its_host_services_when_the_plugin_throws()
    {
        var (hostServicesFactory, host) = DisposableHostServices();
        var plugin = new ScriptedFactory((_, _) => throw new InvalidOperationException("boom"));
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(plugin), hostServicesFactory: hostServicesFactory);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, plugin.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        Disposals(host).Should().Be(1);
    }

    [Fact]
    public async Task A_config_flow_submit_keeps_its_host_services_until_an_abandoned_plugin_task_ends()
    {
        var (hostServicesFactory, host) = DisposableHostServices();
        var plugin = new TaskCompletionSource<ConfigFlowResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((_, _) => plugin.Task);
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory),
            submitTimeoutMs: 100, hostServicesFactory: hostServicesFactory);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        Disposals(host).Should().Be(0, "the plugin task that ignored the timeout still holds the facade");
        plugin.SetResult(new ConfigFlowResult.Error("late"));
        await WaitUntilAsync(() => Disposals(host) > 0);
        Disposals(host).Should().Be(1);
    }

    [Fact]
    public async Task A_config_flow_submit_cancelled_by_the_caller_keeps_its_host_services_until_the_plugin_task_ends()
    {
        var (hostServicesFactory, host) = DisposableHostServices();
        var pluginTask = new TaskCompletionSource<ConfigFlowResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ScriptedFactory((_, _) => pluginTask.Task);
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), hostServicesFactory: hostServicesFactory);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        using var caller = new CancellationTokenSource();

        var submit = orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), caller.Token);
        await caller.CancelAsync();

        await submit.Invoking(s => s).Should().ThrowAsync<OperationCanceledException>();
        Disposals(host).Should().Be(0, "the plugin task is still running and holds the facade");
        pluginTask.SetResult(new ConfigFlowResult.Error("late"));
        await WaitUntilAsync(() => Disposals(host) > 0);
        Disposals(host).Should().Be(1);
    }

    [Fact]
    public async Task An_action_flow_step_releases_its_host_services_after_the_plugin_returns()
    {
        var (hostServicesFactory, host) = DisposableHostServices();
        var disposalsWhilePluginRan = -1;
        var plugin = new ScriptedActionPlugin(context =>
        {
            disposalsWhilePluginRan = Disposals(context.HostServices);
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("a-step2", "Next")));
        });
        var (orchestrator, flowId) = await StartActionFlowWithAsync(plugin, hostServicesFactory);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        disposalsWhilePluginRan.Should().Be(0);
        Disposals(host).Should().Be(1);
    }

    [Fact]
    public async Task An_action_flow_step_releases_its_host_services_when_the_plugin_throws()
    {
        var (hostServicesFactory, host) = DisposableHostServices();
        var plugin = new ScriptedActionPlugin(_ => throw new InvalidOperationException("boom"));
        var (orchestrator, flowId) = await StartActionFlowWithAsync(plugin, hostServicesFactory);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        Disposals(host).Should().Be(1);
    }

    [Fact]
    public async Task An_action_flow_step_keeps_its_host_services_until_an_abandoned_plugin_task_ends()
    {
        var (hostServicesFactory, host) = DisposableHostServices();
        var pending = new TaskCompletionSource<ConfigFlowResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new ScriptedActionPlugin(_ => pending.Task);
        var (orchestrator, flowId) = await StartActionFlowWithAsync(plugin, hostServicesFactory, submitTimeoutMs: 100);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "a-step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        Disposals(host).Should().Be(0);
        pending.SetResult(new ConfigFlowResult.Error("late"));
        await WaitUntilAsync(() => Disposals(host) > 0);
        Disposals(host).Should().Be(1);
    }

    private const string ClientValueSecret = "0e08000000000000-tlv-secret";

    private sealed class ClientValueActionPlugin(
        string? capability = null, bool throwOnValue = false, bool clientValueFirst = true)
        : IReevePlugin, IInstanceActionFlowProvider
    {
        public List<IReadOnlyDictionary<string, object?>> Submitted { get; } = [];
        public IReadOnlyDictionary<string, object?>? PriorValueSeenOnFinish { get; private set; }

        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new Flow(this, capability, throwOnValue, clientValueFirst)];

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Flow(ClientValueActionPlugin owner, string? capability, bool throwOnValue, bool clientValueFirst)
            : IInstanceActionFlow
        {
            private static ConfigFlowStep ValueStep() => ConfigFlowStep.ClientValue("a-cv", "Phone network", "test.kind",
                new Dictionary<string, string> { ["network"] = "Home" });

            public string ActionId => "phone";
            public string Label => "Use this phone's network";
            public ConfigFlowStep StartStep => clientValueFirst ? ValueStep() : ConfigFlowStep.InfoMessage("a-start", "Start");

            public string? RequiredClientCapability => capability;

            public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
                InstanceActionContext context, CancellationToken cancellationToken)
            {
                owner.Submitted.Add(answers);
                if (stepId == "a-start")
                {
                    return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ValueStep()));
                }

                if (stepId == "a-cv")
                {
                    if (throwOnValue)
                    {
                        throw new InvalidOperationException("adapter refused");
                    }

                    return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(
                        ConfigFlowStep.InfoMessage("a-done", "Done")));
                }

                owner.PriorValueSeenOnFinish = context.PriorStepAnswers["a-cv"];
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
            }
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
        public string All => string.Join('\n', _lines);
        public ILogger CreateLogger(string categoryName) => new Capture(_lines);
        public void Dispose() { }

        private sealed class Capture(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => lines.Enqueue(formatter(state, exception) + exception);
        }
    }

    private sealed record ClientValueHarness(
        ConfigFlowOrchestrator Orchestrator, InMemoryConfigFlowStore Store, string FlowId, ConfigFlowStep FirstStep,
        CapturingLoggerProvider Logs, IAuditWriter Audit, KnownSecretRegistry Secrets);

    private static async Task<ClientValueHarness> StartClientValueFlowAsync(ClientValueActionPlugin plugin)
    {
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        instanceManager.GetPluginTypeIdAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(factory.PluginTypeId));
        var logs = new CapturingLoggerProvider();
        var audit = Substitute.For<IAuditWriter>();
        var secrets = new KnownSecretRegistry();
        var store = new InMemoryConfigFlowStore();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), pluginInstanceManager: instanceManager,
            auditWriter: audit, logs: LoggerFactory.Create(b => b.AddProvider(logs)), knownSecrets: secrets);
        var (flowId, first) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "phone", CancellationToken.None);
        return new ClientValueHarness(orchestrator, store, flowId, first, logs, audit, secrets);
    }

    [Fact]
    public async Task A_client_value_answer_that_arrives_as_json_reaches_the_plugin_as_a_plain_string()
    {
        var plugin = new ClientValueActionPlugin();
        var h = await StartClientValueFlowAsync(plugin);

        await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-cv",
            new Dictionary<string, object?> { ["value"] = JsonSerializer.SerializeToElement(ClientValueSecret) }, CancellationToken.None);

        plugin.Submitted.Should().ContainSingle().Which["value"].Should().BeOfType<string>().Which.Should().Be(ClientValueSecret);
    }

    [Fact]
    public async Task A_client_value_answer_is_encrypted_in_the_stored_flow_state_and_decrypted_only_for_the_plugin()
    {
        var plugin = new ClientValueActionPlugin();
        var h = await StartClientValueFlowAsync(plugin);

        var next = await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-cv",
            new Dictionary<string, object?> { ["value"] = ClientValueSecret }, CancellationToken.None);

        next.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        plugin.Submitted.Should().ContainSingle().Which["value"].Should().Be(ClientValueSecret);
        var stored = h.Store.Peek(h.FlowId);
        stored.StepAnswers["a-cv"]["value"]!.ToString().Should().StartWith("enc:");
        JsonSerializer.Serialize(stored, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Should().NotContain(ClientValueSecret);

        h.Store.RoundTrip(h.FlowId);
        await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-done", new Dictionary<string, object?>(), CancellationToken.None);
        plugin.PriorValueSeenOnFinish!["value"].Should().Be(ClientValueSecret,
            "a later step's prior answers are decrypted for the plugin");
    }

    [Fact]
    public async Task A_client_value_answer_is_registered_as_a_known_secret_and_stays_out_of_logs_and_audit()
    {
        var plugin = new ClientValueActionPlugin(throwOnValue: true);
        var h = await StartClientValueFlowAsync(plugin);

        var result = await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-cv",
            new Dictionary<string, object?> { ["value"] = ClientValueSecret }, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        h.Secrets.Mask($"leaked {ClientValueSecret}").Should().NotContain(ClientValueSecret);
        h.Logs.All.Should().NotContain(ClientValueSecret);
        foreach (var call in h.Audit.ReceivedCalls())
        {
            JsonSerializer.Serialize(call.GetArguments()[0]).Should().NotContain(ClientValueSecret);
        }
    }

    [Fact]
    public async Task A_client_value_answer_is_encrypted_even_when_the_persisted_sensitive_set_does_not_name_it()
    {
        var plugin = new ClientValueActionPlugin();
        var h = await StartClientValueFlowAsync(plugin);
        h.Store.Replace(h.Store.Peek(h.FlowId) with { SensitiveFieldsByStep = null });

        await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-cv",
            new Dictionary<string, object?> { ["value"] = ClientValueSecret }, CancellationToken.None);

        h.Store.Peek(h.FlowId).StepAnswers["a-cv"]["value"]!.ToString().Should().StartWith("enc:");
    }

    [Fact]
    public async Task A_client_value_start_step_reaches_the_client_with_its_kind_and_hints()
    {
        var h = await StartClientValueFlowAsync(new ClientValueActionPlugin());

        h.FirstStep.Mode.Should().Be(ConfigFlowStepMode.ClientValue);
        h.FirstStep.ClientValueKind.Should().Be("test.kind");
        h.FirstStep.ClientValueHints.Should().BeEquivalentTo(new Dictionary<string, string> { ["network"] = "Home" });
    }

    public static TheoryData<string, Dictionary<string, object?>> RefusedClientValueAnswers => new()
    {
        { "empty value", new() { ["value"] = "" } },
        { "blank value", new() { ["value"] = "   " } },
        { "no value", new() },
        { "other field only", new() { ["other"] = "x" } },
        { "extra field", new() { ["value"] = ClientValueSecret, ["extra"] = "x" } },
        { "non-string value", new() { ["value"] = 42 } },
        { "null value", new() { ["value"] = null } },
    };

    [Theory]
    [MemberData(nameof(RefusedClientValueAnswers))]
    public async Task A_client_value_submit_that_is_not_exactly_one_non_empty_value_is_refused_without_calling_the_plugin(
        string _, Dictionary<string, object?> answers)
    {
        var plugin = new ClientValueActionPlugin();
        var h = await StartClientValueFlowAsync(plugin);

        var result = await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-cv", answers, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Retry>().Which.Message.Should().NotContain(ClientValueSecret);
        plugin.Submitted.Should().BeEmpty();
        h.Store.HasFlow(h.FlowId).Should().BeTrue("a refused answer leaves the flow open for a correct one");
        h.Store.Peek(h.FlowId).StepAnswers.Should().NotContainKey("a-cv");
    }

    [Fact]
    public async Task A_client_value_answer_delivered_as_a_json_element_is_encrypted_like_a_string()
    {
        var plugin = new ClientValueActionPlugin();
        var h = await StartClientValueFlowAsync(plugin);

        var next = await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-cv",
            new Dictionary<string, object?> { ["value"] = JsonSerializer.SerializeToElement(ClientValueSecret) },
            CancellationToken.None);

        next.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        plugin.Submitted.Single()["value"]!.ToString().Should().Be(ClientValueSecret);
        var stored = h.Store.Peek(h.FlowId);
        stored.StepAnswers["a-cv"]["value"]!.ToString().Should().StartWith("enc:");
        JsonSerializer.Serialize(stored, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Should().NotContain(ClientValueSecret);
        h.Secrets.Mask($"leaked {ClientValueSecret}").Should().NotContain(ClientValueSecret);
    }

    [Fact]
    public async Task A_client_value_step_reached_mid_flow_encrypts_and_refuses_like_a_start_step()
    {
        var plugin = new ClientValueActionPlugin(clientValueFirst: false);
        var h = await StartClientValueFlowAsync(plugin);
        var reached = await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-start",
            new Dictionary<string, object?>(), CancellationToken.None);
        reached.Should().BeOfType<ConfigFlowSubmitResult.NextStep>().Which.Step.Mode
            .Should().Be(ConfigFlowStepMode.ClientValue);
        plugin.Submitted.Clear();

        var refused = await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-cv",
            new Dictionary<string, object?> { ["value"] = ClientValueSecret, ["extra"] = "x" }, CancellationToken.None);
        refused.Should().BeOfType<ConfigFlowSubmitResult.Retry>();
        plugin.Submitted.Should().BeEmpty();

        var accepted = await h.Orchestrator.SubmitAsync(TestUserId, h.FlowId, "a-cv",
            new Dictionary<string, object?> { ["value"] = ClientValueSecret }, CancellationToken.None);

        accepted.Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        plugin.Submitted.Should().ContainSingle().Which["value"].Should().Be(ClientValueSecret);
        var stored = h.Store.Peek(h.FlowId);
        stored.StepAnswers["a-cv"]["value"]!.ToString().Should().StartWith("enc:");
        JsonSerializer.Serialize(stored, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Should().NotContain(ClientValueSecret);
    }

    [Fact]
    public void A_flow_that_does_not_declare_a_client_capability_has_none()
    {
        IInstanceActionFlow flow = new ClientValueActionPlugin().InstanceActionFlows.Single();

        flow.RequiredClientCapability.Should().BeNull();
        ((IInstanceActionFlow)new MinimalActionFlow()).RequiredClientCapability.Should().BeNull(
            "a flow that does not implement the member has none");
    }

    private sealed class MinimalActionFlow : IInstanceActionFlow
    {
        public string ActionId => "minimal";
        public string Label => "Minimal";
        public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage("s", "S");

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            InstanceActionContext context, CancellationToken cancellationToken)
            => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
    }

    private sealed class ClientValueConfigFactory : IPluginFactory, IConfigFlowFactory
    {
        public string? SeenValue { get; private set; }
        public Type? SeenValueType { get; private set; }
        public string PluginTypeId => "test-client-value";
        public string DisplayName => "Client value";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
        public ConfigFlowStep? StartStep => ConfigFlowStep.ClientValue("cv", "Value", "test.kind");

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            if (stepId == "next")
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(
                    new Dictionary<string, object?> { ["value"] = SeenValue }));
            }

            SeenValue = answers["value"]?.ToString();
            SeenValueType = answers["value"]?.GetType();
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage("next", "Next")));
        }
    }

    [Fact]
    public async Task A_client_value_answer_in_a_config_flow_is_stored_encrypted_and_refused_when_misshaped()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ClientValueConfigFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory));
        var (flowId, step) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        step.ClientValueKind.Should().Be("test.kind");

        var refused = await orchestrator.SubmitAsync(TestUserId, flowId, "cv",
            new Dictionary<string, object?> { ["value"] = ClientValueSecret, ["x"] = "y" }, CancellationToken.None);
        refused.Should().BeOfType<ConfigFlowSubmitResult.Retry>();
        factory.SeenValue.Should().BeNull();

        await orchestrator.SubmitAsync(TestUserId, flowId, "cv",
            new Dictionary<string, object?> { ["value"] = ClientValueSecret }, CancellationToken.None);
        factory.SeenValue.Should().Be(ClientValueSecret);
        store.Peek(flowId).StepAnswers["cv"]["value"]!.ToString().Should().StartWith("enc:");
    }

    [Fact]
    public async Task A_client_value_answer_that_arrives_as_json_reaches_a_config_flow_as_a_plain_string()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ClientValueConfigFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory));
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.SubmitAsync(TestUserId, flowId, "cv",
            new Dictionary<string, object?> { ["value"] = JsonSerializer.SerializeToElement(ClientValueSecret) }, CancellationToken.None);

        factory.SeenValueType.Should().Be<string>();
        factory.SeenValue.Should().Be(ClientValueSecret);
    }

    [Fact]
    public async Task A_config_flow_finish_carrying_the_client_value_field_marks_it_sensitive_for_the_instance()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new ClientValueConfigFactory();
        var management = Substitute.For<IPluginManagementService>();
        management.CreateInstanceAsync(TestUserId, Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(new PluginInstanceResponse(Guid.NewGuid(), factory.PluginTypeId, factory.DisplayName,
                "Client value", true, "Healthy", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), management);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "cv",
            new Dictionary<string, object?> { ["value"] = ClientValueSecret }, CancellationToken.None);

        var finish = await orchestrator.SubmitAsync(TestUserId, flowId, "next",
            new Dictionary<string, object?>(), CancellationToken.None);

        finish.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        await management.Received(1).CreateInstanceAsync(TestUserId,
            Arg.Is<CreatePluginInstanceRequest>(request => request.Config["value"] == ClientValueSecret),
            Arg.Any<CancellationToken>(), Arg.Is<IReadOnlyCollection<string>?>(names => names!.Contains("value")));
    }

    private static readonly Reeve.Application.Configuration.IDeploymentCapabilities PluginInstallOff =
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PluginInstall);

    [Fact]
    public async Task Starting_a_flow_is_refused_while_plugin_install_is_switched_off()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new TwoStepPluginFactory();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), capabilities: PluginInstallOff);

        var act = () => orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("plugin-install");
        store.Deadlines.Should().BeEmpty();
    }

    [Fact]
    public async Task A_finish_that_the_switch_refuses_surfaces_the_refusal_and_ends_the_flow()
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new SensitiveCarryPluginFactory();
        var management = Substitute.For<IPluginManagementService>();
        management.CreateInstanceAsync(TestUserId, Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>())
            .Returns<Task<PluginInstanceResponse>>(_ => throw new Reeve.Application.Configuration.CapabilitySwitchedOffException(
                Reeve.Application.Configuration.CapabilitySwitches.PluginInstall, "Creating a plugin instance is refused."));
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), management);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?> { ["secret"] = "s" }, CancellationToken.None);

        var finish = () => orchestrator.SubmitAsync(TestUserId, flowId, "step2", new Dictionary<string, object?>(), CancellationToken.None);

        await finish.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
        store.HasFlow(flowId).Should().BeFalse();
    }
}
