using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Plugins.Workloads;
using Reeve.Infrastructure.Tests.Workloads.Gateway.Sessions;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Rendering;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core.Rendering;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Manifest;
using Reeve.Workloads.Providers.Docker.Rendering;
using Reeve.Workloads.Providers.Kubernetes.Rendering;
using Reeve.Workloads.Testing;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

internal sealed class ReeveBootstrapComposition : IDisposable
{
    public const string GroupId = "acme.zwave";
    public const string SourceKey = "local";
    public const string FromVersion = "1.0.0";
    public const string ToVersion = "1.1.0";
    public const string ValidManualUrl = "wss://gw.example/base";
    public static readonly Guid GroupInstance = Guid.Parse("5b0c1f7e-2a44-4c1e-9d3a-7e6f1a2b3c4d");
    public static readonly Guid ControllerId = Guid.Parse("0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44");
    public static readonly Guid BridgeId = Guid.Parse("7c3d2e19-81b5-4f0a-a6d4-2b9e8c1f5a37");

    private readonly ServiceProvider root;
    private readonly IServiceScope scope;

    private ReeveBootstrapComposition(ServiceProvider root, CapturingRenderers renderers)
    {
        this.root = root;
        scope = root.CreateScope();
        Renderers = renderers;
    }

    public IServiceProvider Services => scope.ServiceProvider;

    public CapturingRenderers Renderers { get; }

    public static string Row(string provider, string? manualUrl = ValidManualUrl) => manualUrl is null
        ? JsonSerializer.Serialize(new { provider })
        : JsonSerializer.Serialize(new { provider, providers = new { manual = new { externalGatewayUrl = manualUrl } } });

    public static async Task<ReeveBootstrapComposition> BuildAsync(
        string settingsRow,
        Action<IServiceCollection>? replace = null,
        Func<IServiceProvider, InMemoryWorkloadProvider, IWorkloadProvider>? provider = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{GatewayEndpointOptions.SectionName}:BackendNamespace"] = "reeve-backend",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDataProtection();
        var database = Guid.NewGuid().ToString("N");
        var workloads = services
            .AddReeveWorkloads(configuration, ports => ports
                .Use<IWorkloadHostBootstrapSource, ReeveWorkloadHostBootstrapSource>(ServiceLifetime.Scoped)
                .UseReeveSessionSeams())
            .AddEngine().AddKubernetesProvider().AddDockerProvider().AddManualProvider()
            .AddEntityFrameworkStores(options => options.UseInMemoryDatabase(database));

        var settingsSource = new Reeve.Workloads.Testing.InMemoryWorkloadOrchestratorSettingsSource(
            JsonSerializer.Deserialize<Reeve.Workloads.Abstractions.Contracts.WorkloadOrchestratorSettings>(settingsRow));
        var identity = Substitute.For<IWorkloadInstallationIdentity>();
        identity.GetInstallationIdAsync(Arg.Any<CancellationToken>()).Returns("install-1");
        var renderers = new CapturingRenderers(new WorkloadArtifactRendererRegistry(new IWorkloadArtifactRenderer[]
        {
            new ComposeArtifactRenderer(), new EnvArtifactRenderer(), new HelmValuesArtifactRenderer(),
            new KubernetesArtifactRenderer(),
        }));

        services.AddSingleton<IWorkloadOrchestratorSettingsSource>(settingsSource);
        services.AddSingleton(GatewaySettingsDoubles.Json(settingsRow));
        services.AddSingleton(identity);
        services.AddSingleton<IWorkloadGroupManifestSource>(new FakeManifests());
        services.AddSingleton<IWorkloadSessionRegistry>(new SessionRegistryFake());
        services.AddSingleton<IWorkloadArtifactRendererRegistry>(renderers);
        services.AddSingleton(Substitute.For<IWorkloadAuditSink>());
        services.AddSingleton<Reeve.Application.Configuration.IDeploymentCapabilities>(Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);
        services.AddGatewayEndpointOptions(configuration);
        services.AddSingleton<Reeve.Infrastructure.Applications.IPluginPoolWorkloads>(new FixedPluginPoolWorkloads());
        services.AddSingleton(FixedPluginPoolWorkloads.Tokens());
        services.AddSingleton<IWorkloadCredentialPort>(new WorkloadCredentialPort(Substitute.For<IWorkloadTokenService>(), new FixedPluginPoolWorkloads(), FixedPluginPoolWorkloads.Tokens(), new Reeve.Infrastructure.Tests.Cameras.MediaPlane.FixedMediaPlaneCredentials()));
        replace?.Invoke(services);

        foreach (var missing in workloads.FindMissingHostPorts())
        {
            services.AddSingleton(missing.Port, Substitute.For([missing.Port], null));
        }

        var registry = services.Last(d => d.ServiceType == typeof(IWorkloadProviderRegistry));
        services.Remove(registry);
        services.AddSingleton<IWorkloadProviderRegistry>(sp => new InMemoryProviders(
            (IWorkloadProviderRegistry)ActivatorUtilities.CreateInstance(sp, registry.ImplementationType!),
            provider is null ? null : inner => provider(sp, inner)));

        var composition = new ReeveBootstrapComposition(services.BuildServiceProvider(), renderers);
        await composition.SeedAsync();
        return composition;
    }

    public InMemoryWorkloadProvider ProviderFor(WorkloadProviderId provider)
        => ((InMemoryProviders)Services.GetRequiredService<IWorkloadProviderRegistry>()).For(provider);

    public async Task<WorkloadInstance> InstanceAsync(Guid id)
        => (await Services.GetRequiredService<IWorkloadInstanceRepository>().GetByIdAsync(id))!;

    public async Task<WorkloadReconcileInputsResult> InputsAsync(Guid id)
        => await Services.GetRequiredService<IWorkloadReconcileInputsProvider>().GetInputsAsync(await InstanceAsync(id));

    public async Task<WorkloadReconcileOutcome> ReconcileAsync(Guid id)
        => await Services.GetRequiredService<IWorkloadReconcileEngine>().ReconcileInstanceAsync(await InstanceAsync(id));

    public Task<WorkloadUpdatePlan> PlanAsync()
    {
        var port = typeof(GroupManifestUpdatePlanner).GetInterface("IWorkloadUpdatePlanner")!;
        var planner = (GroupManifestUpdatePlanner)Services.GetRequiredService(port);
        return planner.BuildPlanAsync(GroupInstance, ToVersion);
    }

    public Task<WorkloadArtifactRenderResult> RenderAsync(Guid id)
        => Services.GetRequiredService<IWorkloadArtifactService>().RenderAsync(
            id, WorkloadArtifactFormatId.Parse("compose"), revealSecrets: false, actorUserId: null);

    public void Dispose()
    {
        scope.Dispose();
        root.Dispose();
    }

    private async Task SeedAsync()
    {
        await Services.GetRequiredService<IWorkloadGroupRepository>()
            .TryAddAsync(WorkloadGroup.Record(GroupId, SourceKey, FromVersion, DateTimeOffset.UnixEpoch));
        var instances = Services.GetRequiredService<IWorkloadInstanceRepository>();
        await instances.AddAsync(WorkloadInstance.Create(ControllerId, GroupInstance, GroupId, "controller", DateTimeOffset.UnixEpoch));
        await instances.AddAsync(WorkloadInstance.Create(BridgeId, GroupInstance, GroupId, "bridge", DateTimeOffset.UnixEpoch));
    }

    private static DeploymentManifest Manifest(char digest)
    {
        string Env(string name, string key) => $$"""{"name":"{{name}}","from":"bootstrap:{{key}}"}""";
        var env = string.Join(",", Env("REEVE_GATEWAY_URL", "gatewayUrl"), Env("REEVE_BACKEND_URL", "backendBaseUrl"),
            Env("REEVE_WORKLOAD_TOKEN", "workloadToken"),
            Env("REEVE_INSTANCE_ID", "instanceId"), Env("REEVE_SPEC_HASH", "specHash"),
            Env("BRIDGE_HOST", "workloadHost:bridge"));
        var json = $$"""
            {"schemaVersion":1,"workloads":[
              {"id":"controller","displayName":"Controller",
               "image":{"ref":"ghcr.io/acme/controller","digest":"sha256:{{new string(digest, 64)}}"},
               "kind":"service","health":{"mode":"container"},"env":[{{env}}],
               "extensions":{"reeve":{"protocol":{"version":"1","minSupported":"1"},"apiSchema":"3"} } },
              {"id":"bridge","displayName":"Bridge",
               "image":{"ref":"ghcr.io/acme/bridge","digest":"sha256:{{new string(digest, 64)}}"},
               "kind":"service","health":{"mode":"container"},
               "extensions":{"reeve":{"protocol":{"version":"1","minSupported":"1"} } } }]}
            """;
        using var document = JsonDocument.Parse(json);
        var manifest = DeploymentManifestParser.Parse(
            document.RootElement, ReeveManifestExtensionValidator.Registered, out var errors);
        errors.Should().BeEmpty();
        return manifest!;
    }

    private sealed class FakeManifests : IWorkloadGroupManifestSource
    {
        private readonly Dictionary<string, DeploymentManifest> byVersion = new(StringComparer.Ordinal)
        {
            [FromVersion] = Manifest('a'),
            [ToVersion] = Manifest('b'),
        };

        public Task<AvailableGroupManifestRead> GetAvailableAsync(string groupId, CancellationToken cancellationToken = default)
            => Task.FromResult(new AvailableGroupManifestRead { HighestAvailable = byVersion[ToVersion] });

        public Task<GroupManifestRead> GetAtVersionAsync(
            string sourceKey, string groupId, string version, CancellationToken cancellationToken = default)
            => Task.FromResult(byVersion.TryGetValue(version, out var manifest)
                ? new GroupManifestRead(manifest, Refused: false)
                : GroupManifestRead.Absent);
    }

    private sealed class InMemoryProviders(
        IWorkloadProviderRegistry inner, Func<InMemoryWorkloadProvider, IWorkloadProvider>? wrap) : IWorkloadProviderRegistry
    {
        private readonly ConcurrentDictionary<WorkloadProviderId, InMemoryWorkloadProvider> providers = new();
        private readonly ConcurrentDictionary<WorkloadProviderId, IWorkloadProvider> wrapped = new();

        public IReadOnlyCollection<WorkloadProviderId> RegisteredProviders => inner.RegisteredProviders;

        public IReadOnlyCollection<WorkloadProviderDescriptor> Descriptors => inner.Descriptors;

        public WorkloadProviderDescriptor Describe(WorkloadProviderId provider) => inner.Describe(provider);

        public InMemoryWorkloadProvider For(WorkloadProviderId provider)
            => providers.GetOrAdd(provider, id => new InMemoryWorkloadProvider(inner.Describe(id)));

        public IWorkloadProvider Resolve(WorkloadProviderId provider)
            => TryResolve(provider) ?? throw new WorkloadProviderNotRegisteredException(provider);

        public IWorkloadProvider? TryResolve(WorkloadProviderId provider)
            => inner.TryResolve(provider) is null ? null
                : wrap is null ? For(provider) : wrapped.GetOrAdd(provider, id => wrap(For(id)));
    }

    internal sealed class CapturingRenderers(IWorkloadArtifactRendererRegistry inner) : IWorkloadArtifactRendererRegistry
    {
        public List<WorkloadDesiredSpec> Specs { get; } = [];

        public IReadOnlyCollection<WorkloadArtifactFormatId> SupportedFormats => inner.SupportedFormats;

        public IReadOnlyList<WorkloadArtifactFormatId> SelfContainedFormats => inner.SelfContainedFormats;

        public RenderedWorkloadArtifact Render(
            WorkloadArtifactFormatId format, WorkloadDesiredSpec spec, WorkloadArtifactRenderOptions options)
        {
            Specs.Add(spec);
            return inner.Render(format, spec, options);
        }
    }
}
