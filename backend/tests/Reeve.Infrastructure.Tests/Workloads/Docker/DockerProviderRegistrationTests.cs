using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using WorkloadProviderProbeResult = Reeve.Workloads.Abstractions.Contracts.WorkloadProviderProbeResult;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.Providers;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Providers.Docker;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Tests.Workloads.Docker;

public sealed class DockerProviderRegistrationTests
{
    private static ServiceProvider BuildFocusedContainer(bool clustered = false)
    {
        var services = new ServiceCollection();

        services.AddLogging();

        services.AddScoped<IWorkloadOrchestratorSettingsService, StubSettingsService>();
        services.AddScoped<IWorkloadOrchestratorSecretReader, StubSettingsService>();
        services.AddScoped<IWorkloadTokenService, StubTokenService>();

        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);

        services
            .AddReeveWorkloads(configuration)
            .AddEngine()
            .AddDockerProvider();

        if (clustered)
        {
            services.RemoveDockerAutoDetect();
        }

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = false,
        });
    }

    [Fact]
    public void Registry_resolves_the_docker_provider_as_the_docker_impl()
    {
        using var provider = BuildFocusedContainer();

        var registry = provider.GetRequiredService<IWorkloadProviderRegistry>();
        var resolved = registry.TryResolve(DockerProvider.Id);

        resolved!.Provider.Should().Be(DockerProvider.Id);
        provider.GetServices<IWorkloadProvider>().Should().ContainSingle(
            p => p.GetType().Assembly == typeof(DockerProvider).Assembly);
    }

    [Fact]
    public void The_registry_returns_the_provider_singleton()
    {
        using var provider = BuildFocusedContainer();

        var registry = provider.GetRequiredService<IWorkloadProviderRegistry>();
        var singleton = provider.GetRequiredService<IWorkloadProvider>();

        registry.TryResolve(DockerProvider.Id)
            .Should().BeSameAs(registry.TryResolve(DockerProvider.Id));
        singleton.GetType().Assembly.Should().BeSameAs(typeof(DockerProvider).Assembly);
        singleton.Provider.Should().Be(DockerProvider.Id);
    }

    [Fact]
    public void A_docker_probe_is_registered()
    {
        using var provider = BuildFocusedContainer();

        var probes = provider.GetServices<IWorkloadProviderProbe>().ToList();

        probes.Should().ContainSingle(p => p.Provider == DockerProvider.Id);
        probes.Should().ContainSingle(p => p.GetType().Assembly == typeof(DockerProvider).Assembly);
    }

    [Fact]
    public void The_socket_auto_detect_arm_is_resolvable()
    {
        using var provider = BuildFocusedContainer();

        provider.GetServices<IWorkloadProviderAutoDetect>()
            .Should().ContainSingle(
                d => d.Provider == DockerProvider.Id && d.GetType().Assembly == typeof(DockerProvider).Assembly);
    }

    [Fact]
    public void A_clustered_host_has_no_docker_auto_detect_arm_but_still_runs_an_explicit_docker_selection()
    {
        using var provider = BuildFocusedContainer(clustered: true);

        provider.GetServices<IWorkloadProviderAutoDetect>()
            .Should().NotContain(d => d.GetType().Assembly == typeof(DockerProvider).Assembly);
        provider.GetServices<IWorkloadProvider>().Should().ContainSingle(p => p.Provider == DockerProvider.Id);
        provider.GetServices<IWorkloadProviderProbe>().Should().ContainSingle(p => p.Provider == DockerProvider.Id);
        provider.GetRequiredService<ICompiledProviderCatalog>().IsCompiledIn(DockerProvider.Id).Should().BeTrue();
    }

    [Fact]
    public void Resolving_the_singleton_provider_does_not_trip_scope_validation()
    {
        using var provider = BuildFocusedContainer();

        var act = () => provider.GetRequiredService<IWorkloadProvider>();

        act.Should().NotThrow();
    }

    [Fact]
    public void The_compiled_catalog_now_reports_docker_as_compiled_in()
    {
        using var provider = BuildFocusedContainer();

        var catalog = provider.GetRequiredService<ICompiledProviderCatalog>();

        catalog.IsCompiledIn(DockerProvider.Id).Should().BeTrue();

        var docker = catalog.GetProviders().Single(p => p.Provider == DockerProvider.Id);
        docker.CompiledIn.Should().BeTrue();
        docker.UnavailableReason.Should().BeNull();
    }

    [Fact]
    public void An_attachment_source_is_registered_for_docker()
    {
        using var provider = BuildFocusedContainer();

        var sources = provider
            .GetServices<Reeve.Workloads.Abstractions.Network.INetworkAttachmentSource>()
            .ToList();

        sources.Should().ContainSingle(s => s.Provider == DockerProvider.Id);
        sources.Should().ContainSingle(s => s.GetType().Assembly == typeof(DockerProvider).Assembly);
    }

    [Fact]
    public void The_workload_provider_ids_are_frozen()
    {
        KubernetesProvider.Id.Value.Should().Be("kubernetes");
        DockerProvider.Id.Value.Should().Be("docker");
        ManualProvider.Id.Value.Should().Be("manual");
    }

    private sealed class StubSettingsService
        : IWorkloadOrchestratorSettingsService, IWorkloadOrchestratorSecretReader
    {
        public async Task<WorkloadOrchestratorSettings> GetDecryptedSettingsAsync(
            CancellationToken cancellationToken = default)
            => (await GetAsync(cancellationToken)).Settings;

        public Task<WorkloadOrchestratorSettingsResponse> GetAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkloadOrchestratorSettingsResponse
            {
                Settings = new WorkloadOrchestratorSettings(),
                EffectiveProvider = DockerProvider.Id,
                AutoDetected = false,
                Providers = Array.Empty<WorkloadProviderInfo>(),
            });

        public Task<WorkloadOrchestratorSettingsResponse> UpdateAsync(WorkloadOrchestratorSettings settings, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkloadProviderProbeResult> TestAsync(WorkloadProviderId? requestedProvider, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StubTokenService : IWorkloadTokenService
    {
        public Task<WorkloadTokenMintResult> MintAsync(Guid instanceId, DateTimeOffset? expiresAtUtc = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkloadTokenInfo> EnsureSeededTokenAsync(Guid instanceId, string rawToken, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkloadTokenInfo?> ResolveAsync(string? rawToken, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadTokenInfo?>(null);

        public Task<WorkloadTokenInfo?> ResolveStrictAsync(string? rawToken, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadTokenInfo?>(null);

        public Task<WorkloadTokenMintResult> RotateAsync(Guid instanceId, Guid? actorUserId = null, DateTimeOffset? expiresAtUtc = null, CancellationToken cancellationToken = default, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
            => throw new NotSupportedException();

        public Task<WorkloadTokenRevocationResult> RevokeAllForInstanceAsync(Guid instanceId, Guid? actorUserId = null, CancellationToken cancellationToken = default, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
            => Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));

        public Task<WorkloadTokenRevocationResult> RevokeAsync(Guid instanceId, Guid tokenId, Guid? actorUserId = null, CancellationToken cancellationToken = default, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
            => Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));

        public Task<IReadOnlyList<WorkloadTokenInfo>> ListForInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>(Array.Empty<WorkloadTokenInfo>());

        public Task<IReadOnlyList<WorkloadTokenInfo>> GetNearExpiryAsync(DateTimeOffset utcNow, TimeSpan window, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>(Array.Empty<WorkloadTokenInfo>());
    }
}
