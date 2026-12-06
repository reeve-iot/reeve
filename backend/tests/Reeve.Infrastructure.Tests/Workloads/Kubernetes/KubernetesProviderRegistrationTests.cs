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
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using WorkloadProviderProbeResult = Reeve.Workloads.Abstractions.Contracts.WorkloadProviderProbeResult;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core.Providers;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Kubernetes;

public sealed class KubernetesProviderRegistrationTests
{
    private static ServiceProvider BuildFocusedContainer()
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
            .AddKubernetesProvider();

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = false,
        });
    }

    [Fact]
    public void Registry_resolves_the_kubernetes_provider_as_the_k8s_impl()
    {
        using var provider = BuildFocusedContainer();

        var registry = provider.GetRequiredService<IWorkloadProviderRegistry>();
        var resolved = registry.TryResolve(KubernetesProvider.Id);

        resolved!.Provider.Should().Be(KubernetesProvider.Id);
        provider.GetServices<IWorkloadProvider>().Should().ContainSingle(
            p => p.GetType().Assembly == typeof(KubernetesProvider).Assembly);
    }

    [Fact]
    public void A_kubernetes_probe_is_registered()
    {
        using var provider = BuildFocusedContainer();

        var probes = provider.GetServices<IWorkloadProviderProbe>().ToList();

        probes.Should().ContainSingle(p => p.Provider == KubernetesProvider.Id);
        probes.Should().ContainSingle(p => p.GetType().Assembly == typeof(KubernetesProvider).Assembly);
    }

    [Fact]
    public void Resolving_the_singleton_provider_does_not_trip_scope_validation()
    {
        using var provider = BuildFocusedContainer();

        var act = () => provider.GetRequiredService<IWorkloadProvider>();

        act.Should().NotThrow();
    }

    [Fact]
    public void An_attachment_source_is_registered_for_kubernetes()
    {
        using var provider = BuildFocusedContainer();

        var sources = provider
            .GetServices<Reeve.Workloads.Abstractions.Network.INetworkAttachmentSource>()
            .ToList();

        sources.Should().ContainSingle(s => s.Provider == KubernetesProvider.Id);
        sources.Should().ContainSingle(s => s.GetType().Assembly == typeof(KubernetesProvider).Assembly);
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
                EffectiveProvider = KubernetesProvider.Id,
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

        public Task<WorkloadTokenMintResult> RotateAsync(Guid instanceId, Guid? actorUserId = null, DateTimeOffset? expiresAtUtc = null, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkloadTokenRevocationResult> RevokeAllForInstanceAsync(Guid instanceId, Guid? actorUserId = null, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
            => Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));

        public Task<WorkloadTokenRevocationResult> RevokeAsync(Guid instanceId, Guid tokenId, Guid? actorUserId = null, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
            => Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));

        public Task<IReadOnlyList<WorkloadTokenInfo>> ListForInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>(Array.Empty<WorkloadTokenInfo>());

        public Task<IReadOnlyList<WorkloadTokenInfo>> GetNearExpiryAsync(DateTimeOffset utcNow, TimeSpan window, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>(Array.Empty<WorkloadTokenInfo>());
    }
}
