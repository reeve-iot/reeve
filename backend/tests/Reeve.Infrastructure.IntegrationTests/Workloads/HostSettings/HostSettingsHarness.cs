using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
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

    private readonly ServiceProvider provider;

    public HostSettingsHarness(ReeveDbContext db, IDataProtectionProvider? keys = null)
    {
        this.db = db;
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
            Clock);
        ChangeLog = Substitute.For<IChangeLog>();
        Judge = Substitute.For<IWorkloadOrchestratorSettingsJudge>();
        Judge.JudgeAsync(Arg.Any<WorkloadOrchestratorSettings>(), Arg.Any<WorkloadSettingsHostFacts>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadSettingsVerdict());
        Scope = new WorkloadSettingsWriteScope(db, new WorkloadSettingsWriteLock(db), ChangeLog);
        var sourceServices = new ServiceCollection();
        sourceServices.AddScoped(_ => db);
        sourceServices.AddScoped<IWorkloadSettingsStore>(_ => Store);
        Source = new DatabaseWorkloadSettingsSource(sourceServices.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }

    public DatabaseWorkloadSettingsSource Source { get; }

    public TestClock Clock { get; }

    public void UseRealJudge(params Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance[] instances)
    {
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns((IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance>)instances);
        var volumes = Substitute.For<IRetainedVolumeRepository>();
        volumes.ListActiveAsync(Arg.Any<CancellationToken>()).Returns((IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.RetainedVolume>)[]);
        Judge = new WorkloadOrchestratorSettingsJudge(
            Source,
            repository,
            volumes,
            provider.GetRequiredService<ICompiledProviderCatalog>(),
            provider.GetServices<IWorkloadProviderSettingsCodec>(),
            provider.GetServices<IWorkloadProviderAutoDetect>());
        useSourceAsRefresh = true;
    }

    private bool useSourceAsRefresh;

    public WorkloadSettingsWriteScope Scope { get; }

    public IDataProtectionProvider Keys { get; }

    public IWorkloadOrchestratorSettingsRules Rules { get; }

    public WorkloadSettingsStore Store { get; }

    public IChangeLog ChangeLog { get; }

    public IWorkloadOrchestratorSettingsJudge Judge { get; private set; }

    public WorkloadOrchestratorSettingsWriter OrchestratorWriter(bool clustered = false, bool managedProviders = false) => new(
        Scope,
        Store,
        Rules,
        provider.GetRequiredService<ICompiledProviderCatalog>(),
        Judge,
        Served(),
        useSourceAsRefresh ? Source : Substitute.For<IWorkloadSettingsRefresh>(),
        Substitute.For<IWorkloadOrchestratorSettingsChanges>(),
        ManagedSettings(managedProviders),
        new Clustering(clustered),
        NullLogger<WorkloadOrchestratorSettingsWriter>.Instance,
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    private static Reeve.Infrastructure.Workloads.Managed.IManagedWorkloadSettings ManagedSettings(bool providersManaged)
    {
        var managed = Substitute.For<Reeve.Infrastructure.Workloads.Managed.IManagedWorkloadSettings>();
        managed.ProvidersManaged.Returns(providersManaged);
        return managed;
    }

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
          "allowUnpinnedImages": true,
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
            "provider", "reconciliationPaused", "allowUnpinnedImages",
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

internal sealed class GatewayUrlsWriter(WorkloadSettingsWriteScope scope, IWorkloadSettingsStore store)
{
    public async Task<GatewaySettingsRow> ReplaceAsync(GatewaySettingsRow urls, CancellationToken cancellationToken = default)
    {
        await using var write = await scope.BeginAsync(cancellationToken);
        var stored = await store.LoadAsync(cancellationToken) ?? new WorkloadOrchestratorSettings();
        await store.SaveAsync(GatewayUrlsInDocument.With(stored, urls), cancellationToken);
        await write.CommitAsync(appendChangeEntry: true, cancellationToken);
        return urls;
    }
}

internal sealed class Clustering(bool clustered) : Reeve.Infrastructure.Cluster.IOwnershipCoordinationMode
{
    public bool IsClustered { get; } = clustered;
}
