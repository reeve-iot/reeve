using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Reconciling;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings;

internal sealed class HostSettingsHarness
{
    public const string DockerToken = "docker-token-for-tests";

    public const string Kubeconfig = "kubeconfig-for-tests";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-13T10:00:00Z");

    private readonly ReeveDbContext db;

    private readonly IManagedWorkloadSettings managed;

    private readonly ServiceProvider provider;

    public HostSettingsHarness(ReeveDbContext db, IDataProtectionProvider? keys = null, IManagedWorkloadSettings? managed = null)
    {
        this.db = db;
        this.managed = managed ?? new ManagedWorkloadSettings(ProvidersManaged: false, OrchestratorManaged: false);
        Clock = new TestClock(Now);
        Keys = keys ?? new EphemeralDataProtectionProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddReeveWorkloads(configuration).AddEngine().AddDockerProvider().AddKubernetesProvider().AddManualProvider();
        provider = services.BuildServiceProvider();
        Rules = provider.GetRequiredService<IWorkloadOrchestratorSettingsRules>();
        Store = new WorkloadSettingsStore(
            db,
            new RuntimeSettingsStore(db, new RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider), new KnownSecretRegistry()),
            new WorkloadSecretProtection(Keys, Rules),
            this.managed,
            Clock);
        Judge = Substitute.For<IWorkloadOrchestratorSettingsJudge>();
        Judge.JudgeAsync(Arg.Any<WorkloadOrchestratorSettings>(), Arg.Any<WorkloadSettingsHostFacts>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadSettingsVerdict());
        Scope = new WorkloadSettingsWriteScope(db, new WorkloadSettingsWriteLock(db));
        var protection = new WorkloadSecretProtection(Keys, Rules);
        Settings = new ConfigSnapshot<StoredWorkloadSettings, WorkloadSettingsSnapshot>(
            ConfigGroup.Workloads,
            (_, ct) => WorkloadsConfigGroup.LoadAsync(db, ct),
            (stored, _) => WorkloadsConfigGroup.Build(stored, protection, this.managed),
            TimeProvider.System,
            NullLogger<ConfigSnapshot<StoredWorkloadSettings, WorkloadSettingsSnapshot>>.Instance);
    }

    public ConfigSnapshot<StoredWorkloadSettings, WorkloadSettingsSnapshot> Settings { get; }

    public TestClock Clock { get; }

    public void UseRealJudge(params Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance[] instances)
    {
        Instances = instances;
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Instances);
        volumes.ListActiveAsync(Arg.Any<CancellationToken>()).Returns((IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.RetainedVolume>)[]);
        Judge = new WorkloadOrchestratorSettingsJudge(
            new ReloadedSource(Settings),
            repository,
            volumes,
            provider.GetRequiredService<ICompiledProviderCatalog>(),
            provider.GetServices<IWorkloadProviderSettingsCodec>(),
            provider.GetServices<IWorkloadProviderAutoDetect>());
    }

    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();

    private readonly IRetainedVolumeRepository volumes = Substitute.For<IRetainedVolumeRepository>();

    public IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> Instances { get; set; } = [];

    public IWorkloadConsentEnforcer Consent { get; } = Substitute.For<IWorkloadConsentEnforcer>();

    public DeclaredWorkloadSettingsWriter DeclaredWriter(
        IConfiguration declaration,
        IConfigView<WorkloadSettingsSnapshot>? settings = null,
        IConfigView<OpenAlertState>? openAlerts = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton<IWorkloadSettingsStore>(Store);
        services.AddSingleton(Scope);
        services.AddSingleton(Rules);
        services.AddSingleton(Judge);
        services.AddSingleton(repository);
        services.AddSingleton(volumes);
        services.AddSingleton(Consent);
        services.AddSingleton(provider.GetRequiredService<ICompiledProviderCatalog>());
        services.AddSingleton<IAlertRegistry>(new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var secrets = Substitute.For<ISecretResolver>();
        secrets.ResolveUncachedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new SecretProviderException(SecretProviderFailureKind.NotFound, "not found"));
        var time = new FakeTimeProvider(Now);
        return new DeclaredWorkloadSettingsWriter(
            scopes,
            managed,
            new DeclaredWorkloadSettingsReader(declaration, ManagedDirectoryState.None, secrets, new KnownSecretRegistry(), time),
            new ManagedWorkloadJudgement(scopes, new ReloadedSource(Settings)),
            openAlerts ?? new ComputedConfigView<OpenAlertState>(() => Task.Run(async () =>
                AlertsConfigGroup.Build(await AlertsConfigGroup.LoadAsync(db, CancellationToken.None))).GetAwaiter().GetResult()),
            settings ?? new ComputedConfigView<WorkloadSettingsSnapshot>(() => Task.Run(async () =>
            {
                await Settings.ReloadAsync(CancellationToken.None);
                return Settings.TryGet();
            }).GetAwaiter().GetResult()),
            time,
            NullLogger<DeclaredWorkloadSettingsWriter>.Instance);
    }

    public WorkloadSettingsWriteScope Scope { get; }

    public IDataProtectionProvider Keys { get; }

    public IWorkloadOrchestratorSettingsRules Rules { get; }

    public WorkloadSettingsStore Store { get; }

    public IWorkloadOrchestratorSettingsJudge Judge { get; private set; }

    public WorkloadOrchestratorSettingsWriter OrchestratorWriter() => new(
        Scope,
        Store,
        Rules,
        provider.GetRequiredService<ICompiledProviderCatalog>(),
        Judge,
        Served(),
        managed,
        DeploymentCapabilities.All);

    public WorkloadProviderId ActiveProvider { get; set; } = Reeve.Workloads.Providers.Kubernetes.KubernetesProvider.Id;

    public void JudgeAnswers(WorkloadProviderId active, WorkloadProviderId requested, params WorkloadSettingsBlock[] blocks) =>
        Judge.JudgeAsync(Arg.Any<WorkloadOrchestratorSettings>(), Arg.Any<WorkloadSettingsHostFacts>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadSettingsVerdict { ActiveProvider = active, RequestedProvider = requested, Blocks = blocks });

    public static WorkloadSettingsBlock SwitchBlock(WorkloadProviderId boundTo) => new()
    {
        Code = WorkloadSettingsBlockCodes.ProviderSwitchBlocked,
        Reason = "still running",
        Provider = boundTo,
        Instances = [new WorkloadProviderSwitchBlocker { Id = Guid.NewGuid(), GroupId = "acme.zwave", WorkloadId = "controller" }],
    };

    private IWorkloadOrchestratorSettingsService Served()
    {
        var service = Substitute.For<IWorkloadOrchestratorSettingsService>();
        service.GetAsync(Arg.Any<CancellationToken>()).Returns(_ => new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = ActiveProvider,
            AutoDetected = false,
            Providers = [],
        });
        return service;
    }

    public GatewayUrlsWriter GatewayWriter() => new(Scope, Store);

    public static WorkloadOrchestratorSettings Doc(string json) => JsonSerializer.Deserialize<WorkloadOrchestratorSettings>(json)!;

    public static WorkloadOrchestratorSettings Installation(
        string dockerToken = DockerToken, string kubeconfig = Kubeconfig, bool paused = false, string provider = "kubernetes", bool secondRegistry = false) => Doc(
        """
        {
          "provider": "@PROVIDER@",
          "providers": {
            "docker": {
              "socketUri": "unix:///var/run/docker.sock",
              "registryCredentials": [ { "hostPattern": "registry.test", "username": "deploy", "token": "@TOKEN@", "authType": "basic" }@SECOND@ ]
            },
            "kubernetes": { "namespace": "reeve", "kubeconfig": "@KUBECONFIG@", "defaultStorageClassName": "fast" }
          },
          "mirrors": [ { "matchRegistry": "docker.io", "mirrorRegistry": "mirror.test" } ],
          "reconciliationPaused": @PAUSED@
        }
        """.Replace("@PROVIDER@", provider).Replace("@TOKEN@", dockerToken).Replace("@KUBECONFIG@", kubeconfig)
           .Replace("@PAUSED@", paused ? "true" : "false")
           .Replace("@SECOND@", secondRegistry ? $", {{ \"hostPattern\": \"mirror.test\", \"username\": \"other\", \"token\": \"second-{dockerToken}\", \"authType\": \"basic\" }}" : string.Empty));

    public static bool Equivalent(WorkloadOrchestratorSettings left, WorkloadOrchestratorSettings right)
    {
        var a = JsonSerializer.SerializeToNode(left)!;
        var b = JsonSerializer.SerializeToNode(right)!;
        string?[] paths =
        [
            "provider", "reconciliationPaused",
            "providers.docker.socketUri", "providers.docker.registryCredentials.0.hostPattern", "providers.docker.registryCredentials.0.token",
            "providers.kubernetes.namespace", "providers.kubernetes.kubeconfig", "providers.kubernetes.defaultStorageClassName",
            "mirrors.0.matchRegistry", "mirrors.0.mirrorRegistry",
        ];
        return paths.All(path => Pick(a, path!) == Pick(b, path!));
    }

    private static string? Pick(JsonNode root, string path)
    {
        JsonNode? node = root;
        foreach (var part in path.Split('.'))
        {
            node = node switch
            {
                JsonArray array when int.TryParse(part, out var index) => index < array.Count ? array[index] : null,
                JsonObject obj => obj[part],
                _ => null,
            };
        }

        return node?.ToJsonString();
    }

    public async Task<string?> HostRowStateAsync(string feature)
    {
        db.ChangeTracker.Clear();
        return (await db.Database.SqlQuery<string>(
            $"SELECT updated_utc::text || ' ' || document::text AS \"Value\" FROM integration.workload_settings WHERE feature = {feature}").ToListAsync())
            .SingleOrDefault();
    }

    public async Task<string> HostRowsTextAsync()
    {
        db.ChangeTracker.Clear();
        return string.Join(
            "\n",
            await db.Database.SqlQuery<string>($"SELECT document::text AS \"Value\" FROM integration.workload_settings ORDER BY feature").ToListAsync());
    }
}

internal sealed class ReloadedSource(ConfigSnapshot<StoredWorkloadSettings, WorkloadSettingsSnapshot> settings) : IWorkloadOrchestratorSettingsSource
{
    public async ValueTask<WorkloadOrchestratorSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        await settings.ReloadAsync(cancellationToken);
        return settings.Current.Library;
    }
}

internal sealed class GatewayUrlsWriter(WorkloadSettingsWriteScope scope, IWorkloadSettingsStore store)
{
    public async Task<GatewaySettingsRow> ReplaceAsync(GatewaySettingsRow urls, CancellationToken cancellationToken = default)
    {
        await using var write = await scope.BeginAsync(cancellationToken);
        var stored = await store.LoadAsync(cancellationToken) ?? WorkloadSettingsDefaults.Initial();
        await store.SaveAsync(GatewayUrlsInDocument.With(stored, urls), cancellationToken);
        await write.CommitAsync(cancellationToken);
        return urls;
    }
}
