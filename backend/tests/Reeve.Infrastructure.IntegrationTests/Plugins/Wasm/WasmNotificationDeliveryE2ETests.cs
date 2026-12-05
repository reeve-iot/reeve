using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Telemetry;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

[Collection("InfrastructureIntegration")]
public sealed class WasmNotificationDeliveryE2ETests
{
    private const string PluginTypeId = "reeve.example.notification-webhook";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "notification-webhook.wasm"));

    [Fact]
    public async Task Install_start_deliver_uses_the_configured_webhook_url_through_real_libextism()
    {
        File.Exists(FixturePath).Should().BeTrue($"the committed notification fixture must exist at {FixturePath}");

        using var dbContext = TestDbContextFactory.Create(nameof(Install_start_deliver_uses_the_configured_webhook_url_through_real_libextism));
        var dbName = GetTestDbName(nameof(Install_start_deliver_uses_the_configured_webhook_url_through_real_libextism));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(ConnectionStringFor(dbName)), ServiceLifetime.Scoped);
        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton(new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        services.AddSingleton<Reeve.Application.Abstractions.IKnownSecretRegistry>(sp => sp.GetRequiredService<Reeve.Infrastructure.Observability.KnownSecretRegistry>());
        services.AddScoped<IntegrationSettingsStore>();
        services.AddConfigChangeWriter();
        services.AddScoped<IInstanceConfigWriteCoordinator, EfInstanceConfigWriteCoordinator>();
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddSingleton(Reeve.Tests.Shared.IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UtcNow)));
        using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Webhook Notifier", true, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        const string configuredUrl = "https://configured.example/b41-hook";
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        await settingsStore.SaveInstanceConfigAsync(
            instanceId,
            new Dictionary<string, string> { ["url"] = configuredUrl },
            sensitiveFieldNames: null,
            updatedAtUtc: DateTimeOffset.UtcNow);

        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var probe = runtime.LoadModule(FixturePath, new WasmModuleOptions());
        var descriptor = await runtime.DescribeAsync(probe, CancellationToken.None);
        descriptor.Kind.Should().Be(WasmPluginKind.NotificationSink);

        var wasmFactory = new WasmPluginFactoryProxy(
            PluginTypeId, FixturePath, descriptor,
            new PluginManifestPermissions(
                new[] { PluginPermissions.HttpOutbound }, Array.Empty<string>(),
                Array.Empty<string>(), Array.Empty<string>()),
            runtime);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [PluginTypeId] = wasmFactory },
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        var handler = new CapturingHandler();
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(_ => new HttpClient(handler));
        var hostServicesFactory = Substitute.For<IPluginHostServicesFactory>();
        hostServicesFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PluginHostServicesContext>();
                return Task.FromResult<IPluginHostServices>(
                    new GrantedEgressHost(egress, ctx.Logger, new[] { PluginPermissions.HttpOutbound }));
            });

        var systemUserResolver = Substitute.For<IPluginSystemUserResolver>();
        systemUserResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        var systemClock = Substitute.For<ISystemClock>();
        systemClock.UtcNow.Returns(DateTimeOffset.UtcNow);

        var manager = new PluginInstanceManager(
            registry,
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            Substitute.For<IPluginDeviceOwnershipIndex>(),
            scopeFactory,
            NullLoggerFactory.Instance,
            hostServicesFactory,
            systemUserResolver,
            systemClock,
            NullLogger<PluginInstanceManager>.Instance,
            new DomainMetrics(new DummyMeterFactory()),
            Substitute.For<IPluginPreflightValidator>(),
            Substitute.For<ICompatibilityEnforcer>(),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
            assemblyPaths: new InstalledAssemblyPaths(Microsoft.Extensions.Options.Options.Create(new PluginsOptions()), scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));


        await manager.StartInstanceAsync(instanceId, CancellationToken.None);
        manager.GetOutputPlugin(instanceId).Should().NotBeNull("the WASM notification sink must be running after start");

        var authorizationService = Substitute.For<IAuthorizationService>();
        var integrationService = new IntegrationService(
            dbContext,
            settingsStore,
            Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>(),
            authorizationService,
            systemClock,
            manager);

        var actorUserId = Guid.NewGuid();
        var response = await integrationService.TestNotificationAsync(
            actorUserId, instanceId, new TestNotificationRequest("Hi", "Body here", "info"), CancellationToken.None);

        response.Results.Should().Contain(r => r.Success, "the configured webhook must deliver successfully");
        handler.LastRequest.Should().NotBeNull("the guest's http_fetch must reach the host egress");
        handler.LastRequest!.Method.Should().Be(HttpMethod.Post);
        handler.LastRequest.RequestUri!.ToString().Should().Be(configuredUrl,
            "delivery must use the PER-INSTANCE configured webhook URL, not the fixture's hardcoded fallback");
        handler.LastBody.Should().NotBeNullOrEmpty("the guest must POST a notification body to the configured webhook");

        await manager.StopAllAsync(CancellationToken.None);
    }

    private static string ConnectionStringFor(string dbName) =>
        $"Host={TestDbHost};Port={TestDbPort};Database={dbName};Username=reeve;Password=reeve;Include Error Detail=true;Pooling=false;Command Timeout=120";

    private static string TestDbHost => GetTestDbField("PostgresHost");
    private static int TestDbPort => int.Parse(GetTestDbField("PostgresPort"));

    private static string GetTestDbField(string name)
    {
        var t = typeof(TestDbContextFactory);
        var prop = t.GetProperty(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return prop!.GetValue(null)!.ToString()!;
    }

    private static string GetTestDbName(string databaseName)
    {
        var t = typeof(TestDbContextFactory);
        var m = t.GetMethod("GetDbName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (string)m!.Invoke(null, new object[] { databaseName })!;
    }

    private sealed class GrantedEgressHost(IHttpEgress egress, Microsoft.Extensions.Logging.ILogger logger, string[] granted) : IPluginHostServices
    {
        public IPluginAuditSink AuditSink => throw new NotSupportedException();
        public IDeviceEventSink DeviceEvents => throw new NotSupportedException();
        public Microsoft.Extensions.Caching.Memory.IMemoryCache Cache => throw new NotSupportedException();
        public Microsoft.Extensions.Logging.ILogger Logger { get; } = logger;
        public PluginAbstractions.Repairs.IPluginIssueRegistry IssueRegistry => throw new NotSupportedException();
        public IPluginDataProtector DataProtector => throw new NotSupportedException();
        public string ReplicaId => "test-replica";
        public IReadOnlyCollection<string> GrantedPermissions { get; } = granted;
        public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.FromNames(Array.Empty<string>());

        public T? TryGet<T>() where T : class => typeof(T) == typeof(IHttpEgress) ? (T)egress : null;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content is not null)
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private sealed class DummyMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => new(options);
        public void Dispose() { }
    }
}
