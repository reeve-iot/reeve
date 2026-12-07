using AuditEntry = Reeve.Workloads.Abstractions.WorkloadAuditEntry;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Microsoft.Extensions.Options;
using NSubstitute;
using System.Text.Json;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using WorkloadProviderProbeResult = Reeve.Workloads.Abstractions.Contracts.WorkloadProviderProbeResult;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Rendering;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.Rendering;
using Reeve.Workloads.Providers.Docker.Rendering;
using Reeve.Workloads.Providers.Kubernetes.Rendering;
using Reeve.Workloads.Testing;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Core.Providers;

using Reeve.Workloads.Domain;
using Reeve.PluginDeployment;
namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class TakeoverArtifactRevealTests
{
    private const string PluginTypeId = "acme.zwave";
    private const string WorkloadId = "controller";
    private const string VolumeId = "state";
    private const string GatewayUrl = "wss://gw.example";
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Fact]
    public async Task Takeover_render_pins_the_same_volume_names_and_references_the_existing_token_without_minting()
    {
        var h = BuildRenderer(externalGatewayUrl: GatewayUrl, withVolume: true);

        await h.Renderer.RenderTakeoverAsync(h.Instance, CancellationToken.None);

        var expectedVolumeName = DockerResourceNamer.Instance.VolumeName(new WorkloadNamingSubject { GroupId = PluginTypeId, WorkloadId = WorkloadId, Inst8 = h.Instance.Inst8 }, VolumeId);
        var compose = h.Captured.Single(c => c.Format == WorkloadArtifactFormatId.Parse("compose"));
        var composeContent = compose.Result.Workloads.Single().Artifact!.PrimaryContent;
        composeContent.Should().Contain($"name: \"{expectedVolumeName}\"",
            "the takeover compose pins the EXACT live docker volume name so a manual re-run adopts the same volume");

        h.Captured.Should().NotBeEmpty().And.OnlyContain(c => c.RevealToken == false,
            "the takeover render is external-secret mode — it references the token, never reveals/mints it");
        composeContent.Should().Contain("REEVE_WORKLOAD_TOKEN",
            "the artifact references the EXISTING per-instance workload token (the operator supplies its value)");
        h.Captured.Should().NotBeEmpty().And.OnlyContain(c => c.Result.SecretsRevealed == false);

        h.Tokens.MintCount.Should().Be(0, "the switch does NOT mint a new token — the existing one is referenced");
        h.Tokens.RotateCount.Should().Be(0, "the switch does NOT rotate the token (rotation stays an explicit operator action)");
        h.Tokens.RevokeCount.Should().Be(0, "the switch does NOT revoke the token — the running sidecar's session survives");
    }

    [Fact]
    public async Task Takeover_render_produces_both_the_compose_and_kubernetes_artifacts()
    {
        var h = BuildRenderer(externalGatewayUrl: GatewayUrl, withVolume: true);

        await h.Renderer.RenderTakeoverAsync(h.Instance, CancellationToken.None);

        h.Captured.Select(c => c.Format).Should().Equal(
            WorkloadArtifactFormatId.Parse("compose"), WorkloadArtifactFormatId.Parse("kubernetes"));
        h.Captured.Should().NotBeEmpty().And.OnlyContain(c => c.Result.Outcome == WorkloadArtifactRenderOutcome.Success);
    }

    [Fact]
    public async Task Takeover_render_writes_a_per_render_audit_entry_and_never_a_token_reveal_audit()
    {
        var h = BuildRenderer(externalGatewayUrl: GatewayUrl, withVolume: true);

        await h.Renderer.RenderTakeoverAsync(h.Instance, CancellationToken.None);

        var takeoverAudits = h.Audit.Entries
            .Where(e => e.Action == WorkloadArtifactTakeoverRenderer.TakeoverAuditAction).ToList();
        takeoverAudits.Should().HaveCount(2, "one per-render audit entry per rendered format (compose + kubernetes)");
        takeoverAudits.Should().NotBeEmpty().And.OnlyContain(e => e.EntityId == h.Instance.Id);
        takeoverAudits.Should().NotBeEmpty().And.OnlyContain(e => e.EntityType == "workload-instance");
        h.Audit.Entries.Should().NotContain(e => e.Action == "workloads.artifact.revealed",
            "a takeover render is external-secret mode — it never writes a token-reveal audit");
    }

    [Fact]
    public async Task A_gateway_url_preflight_failure_throws_so_the_switch_aborts()
    {
        var h = BuildRenderer(externalGatewayUrl: null, withVolume: true);

        var act = async () => await h.Renderer.RenderTakeoverAsync(h.Instance, CancellationToken.None);

        await act.Should().ThrowAsync<WorkloadSwitchTakeoverRenderException>();
        h.Tokens.MintCount.Should().Be(0);
        h.Audit.Entries.Should().NotContain(e => e.Action == WorkloadArtifactTakeoverRenderer.TakeoverAuditAction,
            "an aborted render leaves no 'rendered' audit trail");
    }

    [Fact]
    public async Task An_unknown_instance_throws_rather_than_silently_no_opping()
    {
        var h = BuildRenderer(externalGatewayUrl: GatewayUrl, withVolume: true);
        var ghost = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), PluginTypeId, WorkloadId, Now);

        var act = async () => await h.Renderer.RenderTakeoverAsync(ghost, CancellationToken.None);

        await act.Should().ThrowAsync<WorkloadSwitchTakeoverRenderException>();
    }

    [Fact]
    public void The_real_renderer_is_registered_last_wins_over_the_noop_default()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IWorkloadArtifactService>(new NoOpArtifactService());
        services.AddSingleton<IWorkloadAuditSink>(new RecordingAuditWriter());
        services.AddSingleton<IWorkloadArtifactRendererRegistry>(RealRegistry());
        services.AddScoped<IWorkloadSwitchTakeoverRenderer, NoOpWorkloadSwitchTakeoverRenderer>();
        services.AddScoped<IWorkloadSwitchTakeoverRenderer, WorkloadArtifactTakeoverRenderer>();

        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetRequiredService<IWorkloadSwitchTakeoverRenderer>();

        resolved.Should().BeOfType<WorkloadArtifactTakeoverRenderer>(
            "the real renderer is registered AFTER the NoOp, so last-registration-wins resolves the real one");
    }

    [Fact]
    public async Task An_approved_switch_drives_the_real_renderer_through_the_gated_machinery()
    {
        var w = BuildSwitchWiring();

        var result = await w.Switch.SwitchToManualAsync(
            w.Instance.Id, actorUserId: Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadProviderSwitchOutcome.Success);
        w.Captured.Select(c => c.Format).Should().Equal(
            WorkloadArtifactFormatId.Parse("compose"), WorkloadArtifactFormatId.Parse("kubernetes"));
        w.Tokens.MintCount.Should().Be(0);
        w.Tokens.RotateCount.Should().Be(0);
        w.Audit.Entries.Count(e => e.Action == WorkloadArtifactTakeoverRenderer.TakeoverAuditAction).Should().Be(2);
        w.Audit.Entries.Should().Contain(e => e.Action == "workloads.provider.switched-to-manual");
    }

    private sealed record RendererHarness(
        WorkloadArtifactTakeoverRenderer Renderer,
        WorkloadInstance Instance,
        CapturingArtifactService Capturing,
        FakeTokenService Tokens,
        RecordingAuditWriter Audit)
    {
        public IReadOnlyList<CapturingArtifactService.Call> Captured => Capturing.Calls;
    }

    private static RendererHarness BuildRenderer(string? externalGatewayUrl, bool withVolume)
    {
        var repo = new FakeRepository();
        var instance = SeedHealthyManaged(repo);

        var tokens = new FakeTokenService();
        var audit = new RecordingAuditWriter();
        var real = RealArtifactService(repo, withVolume, externalGatewayUrl, tokens, audit);

        var capturing = new CapturingArtifactService(real);
        var renderer = new WorkloadArtifactTakeoverRenderer(
            capturing, RealRegistry(), audit, NullLogger<WorkloadArtifactTakeoverRenderer>.Instance);

        return new RendererHarness(renderer, instance, capturing, tokens, audit);
    }

    private sealed record SwitchWiring(
        WorkloadProviderSwitchService Switch,
        WorkloadInstance Instance,
        CapturingArtifactService Capturing,
        FakeTokenService Tokens,
        RecordingAuditWriter Audit)
    {
        public IReadOnlyList<CapturingArtifactService.Call> Captured => Capturing.Calls;
    }

    private static SwitchWiring BuildSwitchWiring()
    {
        var repo = new FakeRepository();
        var instance = SeedHealthyManaged(repo);

        var tokens = new FakeTokenService();
        var audit = new RecordingAuditWriter();
        var real = RealArtifactService(repo, withVolume: true, externalGatewayUrl: GatewayUrl, tokens, audit);
        var capturing = new CapturingArtifactService(real);
        var renderer = new WorkloadArtifactTakeoverRenderer(capturing, RealRegistry(), audit, NullLogger<WorkloadArtifactTakeoverRenderer>.Instance);

        var @switch = new WorkloadProviderSwitchService(
            repo,
            ShippedProviders(),
            new StubIntentProvider(),
            renderer,
            new NoOpWorkloadManagedOwnershipReleaser(),
            new GrantingLockProvider(),
            new FakeClusterBus(),
            audit,
            new FixedClock(Now),
            NullLogger<WorkloadProviderSwitchService>.Instance);

        return new SwitchWiring(@switch, instance, capturing, tokens, audit);
    }

    private static WorkloadProviderRegistry ShippedProviders() => new WorkloadProviderRegistry(
        [
            new InMemoryWorkloadProvider(KubernetesProvider.Descriptor),
            new InMemoryWorkloadProvider(DockerProvider.Descriptor),
            new InMemoryWorkloadProvider(ManualProvider.Descriptor),
        ]);

    private static IWorkloadArtifactService RealArtifactService(
        FakeRepository repo,
        bool withVolume,
        string? externalGatewayUrl,
        FakeTokenService tokens,
        RecordingAuditWriter audit)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddWorkloadEngineForTest(configuration);

        services.AddSingleton<IWorkloadInstanceRepository>(repo);
        services.AddSingleton<IWorkloadReconcileInputsProvider>(new FakeInputsProvider(withVolume));
        services.AddSingleton<IWorkloadOrchestratorSettingsService>(new FakeSettings());
        services.AddSingleton(GatewaySettingsDoubles.Json(
            JsonSerializer.Serialize(new { providers = new { manual = new { externalGatewayUrl } } })));
        services.AddGatewayEndpointOptions(configuration);
        services.AddScoped<IWorkloadHostBootstrapSource, ReeveWorkloadHostBootstrapSource>();
        services.AddSingleton<IWorkloadCredentialPort>(
            new Reeve.Infrastructure.Workloads.WorkloadCredentialPort(tokens));
        services.AddSingleton<IWorkloadAuditSink>(audit);
        services.AddSingleton<IWorkloadArtifactRendererRegistry>(RealRegistry());
        services.AddSingleton<IWorkloadProvider>(new InMemoryWorkloadProvider(ManualProvider.Descriptor));

        return services.BuildServiceProvider().GetRequiredService<IWorkloadArtifactService>();
    }

    private static WorkloadArtifactRendererRegistry RealRegistry()
        => new(new IWorkloadArtifactRenderer[]
        {
            new ComposeArtifactRenderer(),
            new EnvArtifactRenderer(),
            new HelmValuesArtifactRenderer(),
            new KubernetesArtifactRenderer(),
        });

    private static WorkloadInstance SeedHealthyManaged(FakeRepository repo)
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), PluginTypeId, WorkloadId, Now);
        instance.SetProvider(KubernetesProvider.Id, Now);
        instance.SetAppliedSpecHash("sha256:applied", Now);
        instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, Now);
        instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, Now);
        repo.Add(instance);
        return instance;
    }

    private sealed class CapturingArtifactService(IWorkloadArtifactService inner) : IWorkloadArtifactService
    {
        public sealed record Call(WorkloadArtifactFormatId Format, bool RevealToken, WorkloadArtifactRenderResult Result);

        private readonly List<Call> _calls = new();
        public IReadOnlyList<Call> Calls => _calls;

        public async Task<WorkloadArtifactRenderResult> RenderAsync(
            Guid instanceId, WorkloadArtifactFormatId format, bool revealToken, Guid? actorUserId, CancellationToken cancellationToken = default)
        {
            var result = await inner.RenderAsync(instanceId, format, revealToken, actorUserId, cancellationToken);
            _calls.Add(new Call(format, revealToken, result));
            return result;
        }
    }

    private sealed class NoOpArtifactService : IWorkloadArtifactService
    {
        public Task<WorkloadArtifactRenderResult> RenderAsync(
            Guid instanceId, WorkloadArtifactFormatId format, bool revealToken, Guid? actorUserId, CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkloadArtifactRenderResult { Outcome = WorkloadArtifactRenderOutcome.Success });
    }

    private sealed class FakeRepository : IWorkloadInstanceRepository
    {
        private readonly Dictionary<Guid, WorkloadInstance> _store = new();

        public void Add(WorkloadInstance instance) => _store[instance.Id] = instance;

        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(_store.TryGetValue(id, out var i) ? i : null);

        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadInstance?>(_store.Values.FirstOrDefault(i => i.GroupInstanceId == pluginInstanceId && i.WorkloadId == workloadId));

        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(_store.Values.Where(i => i.GroupInstanceId == pluginInstanceId).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(_store.Values.Where(i => i.State == state).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(_store.Values.ToList());

        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<WorkloadInstanceState, int>>(new Dictionary<WorkloadInstanceState, int>());

        public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) { Add(instance); return Task.CompletedTask; }
        public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) { Add(instance); return Task.CompletedTask; }
        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) { _store.Remove(instance.Id); return Task.CompletedTask; }
    }

    private sealed class FakeSettings : IWorkloadOrchestratorSettingsService
    {
        public Task<WorkloadOrchestratorSettingsResponse> GetAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkloadOrchestratorSettingsResponse
            {
                Settings = new WorkloadOrchestratorSettings(),
                EffectiveProvider = ManualProvider.Id,
                AutoDetected = true,
                Providers = [],
            });

        public Task<WorkloadOrchestratorSettingsResponse> UpdateAsync(WorkloadOrchestratorSettings settings, CancellationToken cancellationToken = default)
            => GetAsync(cancellationToken);

        public Task<WorkloadProviderProbeResult> TestAsync(WorkloadProviderId? requestedProvider, CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkloadProviderProbeResult { Provider = ManualProvider.Id, ProbeAvailable = false });
    }

    private sealed class FakeInputsProvider(bool withVolume) : IWorkloadReconcileInputsProvider
    {
        public Task<WorkloadReconcileInputsResult> GetInputsAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
        {
            if (instance.WorkloadId != WorkloadId)
            {
                return Task.FromResult(WorkloadReconcileInputsResult.NotDeclared);
            }

            var volumes = withVolume
                ? new[] { new WorkloadVolume { Id = VolumeId, MountPath = "/data", Size = "1Gi", Criticality = VolumeCriticality.Critical } }
                : Array.Empty<WorkloadVolume>();

            return Task.FromResult(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
            {
                WorkloadManifest = new WorkloadManifest
                {
                    Id = instance.WorkloadId,
                    DisplayName = instance.WorkloadId,
                    Image = new WorkloadImage { Ref = "registry.example/zwave-js", Digest = "sha256:" + new string('a', 64) },
                    Kind = WorkloadKind.SingleNode,
                    Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
                    Volumes = volumes,
                    Env =
                    [
                        new WorkloadEnv { Name = "REEVE_GATEWAY_URL", From = "bootstrap:gatewayUrl" },
                        new WorkloadEnv { Name = "REEVE_WORKLOAD_TOKEN", From = "bootstrap:workloadToken" },
                    ],
                },
                ResolvedParameters = new Dictionary<string, string?>(StringComparer.Ordinal),
                Settings = new WorkloadOrchestratorSettings(),
                Bootstrap = new WorkloadBootstrapContext
            {
                InstanceId = instance.Id,
                SecretName = "reeve-" + instance.WorkloadId + "-secret",
                Values = ReeveBootstrapValueProvider.Resolve(new ReeveBootstrapInputs { InstanceId = instance.Id, GatewayBaseUrl = "wss://placeholder/ignored" }),
            },
                EffectiveProvider = ManualProvider.Descriptor,
                Namer = DefaultWorkloadResourceNamer.Instance,
                InstallationId = "install-1",
            }));
        }
    }

    private sealed class FakeTokenService : IWorkloadTokenService
    {
        public int MintCount { get; private set; }
        public int RotateCount { get; private set; }
        public int RevokeCount { get; private set; }

        public Task<WorkloadTokenMintResult> MintAsync(Guid instanceId, DateTimeOffset? expiresAtUtc = null, CancellationToken cancellationToken = default)
        {
            MintCount++;
            var info = new WorkloadTokenInfo(Guid.NewGuid(), instanceId, "rwt_abcd", DateTimeOffset.UnixEpoch, null, null, true);
            return Task.FromResult(new WorkloadTokenMintResult("rwt_" + Guid.NewGuid().ToString("N"), info));
        }

        public Task<WorkloadTokenInfo> EnsureSeededTokenAsync(Guid instanceId, string rawToken, CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkloadTokenInfo(Guid.NewGuid(), instanceId, "rwt_seed", DateTimeOffset.UnixEpoch, null, null, true));

        public Task<WorkloadTokenInfo?> ResolveAsync(string? rawToken, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadTokenInfo?>(null);

        public Task<WorkloadTokenInfo?> ResolveStrictAsync(string? rawToken, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadTokenInfo?>(null);

        public Task<WorkloadTokenMintResult> RotateAsync(Guid instanceId, Guid? actorUserId = null, DateTimeOffset? expiresAtUtc = null, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
        {
            RotateCount++;
            return MintAsync(instanceId, expiresAtUtc, cancellationToken);
        }

        public Task<WorkloadTokenRevocationResult> RevokeAllForInstanceAsync(Guid instanceId, Guid? actorUserId = null, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
        {
            RevokeCount++;
            return Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));
        }

        public Task<WorkloadTokenRevocationResult> RevokeAsync(Guid instanceId, Guid tokenId, Guid? actorUserId = null, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
        {
            RevokeCount++;
            return Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));
        }

        public Task<IReadOnlyList<WorkloadTokenInfo>> ListForInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>([]);

        public Task<IReadOnlyList<WorkloadTokenInfo>> GetNearExpiryAsync(DateTimeOffset utcNow, TimeSpan window, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>([]);
    }

    private sealed class RecordingAuditWriter : IWorkloadAuditSink
    {
        public List<Reeve.Workloads.Abstractions.WorkloadAuditEntry> Entries { get; } = new();

        public Task WriteAsync(
            Reeve.Workloads.Abstractions.WorkloadAuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class StubIntentProvider : IActiveWorkloadIntentProvider
    {
        public Task<WorkloadDesiredSpec?> TryGetActiveTargetSpecAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken)
            => Task.FromResult<WorkloadDesiredSpec?>(null);

        public Task<Guid?> GetActiveIntentIdAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
            => Task.FromResult<Guid?>(null);
    }

    private sealed class GrantingLockProvider : IWorkloadLockProvider
    {
        public Task<IWorkloadLock?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
            => Task.FromResult<IWorkloadLock?>(new FakeLock());

        private sealed class FakeLock : IWorkloadLock
        {
            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock, IWorkloadClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }
}
