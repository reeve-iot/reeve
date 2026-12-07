using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using WorkloadProviderProbeResult = Reeve.Workloads.Abstractions.Contracts.WorkloadProviderProbeResult;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.Network;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Testing;
using Xunit;

using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Domain.Network;
using Reeve.Workloads.Domain;
using Reeve.PluginDeployment;
namespace Reeve.Infrastructure.IntegrationTests.Workloads.Kubernetes;

public sealed class KubernetesReconcileAttachmentPinGateTests
{
    private static readonly InMemorySettingsService _stubSettings = new();

    private const string Namespace = "reeve";
    private const string NetworksAnnotationKey = "k8s.v1.cni.cncf.io/networks";
    private const string NetworkStatusAnnotationKey = "k8s.v1.cni.cncf.io/network-status";
    private const string WorkloadImageRef = "registry.k8s.io/pause";

    private const string WorkloadImageDigest =
        "sha256:ee6521f290b2168b6e0935a181d4cff9be1ac3f505666ef0e3c98fae8199917a";

    private const string ModuleId = "example.e2e";
    private const string WorkloadId = "probe";

    private readonly ITestOutputHelper _output;

    public KubernetesReconcileAttachmentPinGateTests(ITestOutputHelper output) => _output = output;

    private static string? KubeconfigPath => Environment.GetEnvironmentVariable("REEVE_E2E_KUBECONFIG");

    private static string? MultusGate => Environment.GetEnvironmentVariable("REEVE_E2E_MULTUS");

    private static string NadName =>
        Environment.GetEnvironmentVariable("REEVE_E2E_MULTUS_NAD") ?? "iot-macvlan";

    private static void SkipUnlessLive()
    {
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(KubeconfigPath),
            "Set REEVE_E2E_KUBECONFIG=<kubeconfig> (a live k3s cluster with a 'reeve' namespace) to run the "
                + "apply-time attachment pin gate against a real operator network.");
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(MultusGate),
            $"Set REEVE_E2E_MULTUS=1 to confirm a NAD named {NadName} exists in the '{Namespace}' namespace on that cluster.");
    }

    [Fact]
    public async Task A_pin_naming_an_existing_attachment_lets_the_reconciler_apply_onto_the_operator_network()
    {
        SkipUnlessLive();

        var kubeconfig = KubeconfigPath!;
        var attachment = NadName;
        var provider = BuildProvider(kubeconfig);
        using var raw = RawClient(kubeconfig);
        var ct = TestCt();

        var existence = await provider.GetAttachmentExistenceAsync([attachment], ct);
        _output.WriteLine($"existence status={existence.Status} missing={string.Join(",", existence.MissingAttachments)}");
        existence.Status.Should().Be(WorkloadAttachmentExistenceStatus.Read);
        existence.MissingAttachments.Should().BeEmpty("the NAD the gate is asked about exists on the live cluster");

        var manifest = OperatorNetworkManifest();
        var inputs = ReconcileInputs(manifest, attachment);
        var instance = NewInstance();

        instance.PinAttachment(new WorkloadAttachmentPin { Mode = WorkloadNetworkMode.OperatorNetwork, AttachmentNames = [attachment] }, DateTimeOffset.UnixEpoch);

        var applied = await BuildEngine(provider, inputs).ReconcileInstanceAsync(instance);
        _output.WriteLine($"with a pin: action={applied.Action} reason={applied.Reason} msg={applied.Message}");

        try
        {
            instance.ReadAttachmentPin().Value.Should().NotBeNull("the row carries the pin on the attachment's name");
            applied.Reason.Should().NotBe(WorkloadReconcileReason.AttachmentConfigDrifted,
                "the pin names an attachment that exists, and nothing behind the name is judged");
            applied.Reason.Should().NotBe(WorkloadReconcileReason.AttachmentExistenceUnverifiable);
            instance.AppliedSpecHash.Should().NotBeNull("the apply really happened against the live cluster");

            var pod = await WaitForRunningPodAsync(raw, instance.Id, TimeSpan.FromMinutes(5), ct);
            var annotations = pod.Metadata.Annotations ?? new Dictionary<string, string>();
            annotations.Should().ContainKey(NetworksAnnotationKey);
            annotations[NetworksAnnotationKey].Should().Contain(attachment,
                "the workload the gate let through is really on the operator network, not merely un-parked");
            _output.WriteLine($"pod={pod.Metadata.Name} phase={pod.Status.Phase} annotation={annotations[NetworksAnnotationKey]}");
        }
        finally
        {
            await SafeTeardownAsync(provider, WorkloadRef.FromDesiredSpec(DesiredSpecFor(instance, inputs)));

            await WaitForPodsGoneAsync(raw, instance.Id, TimeSpan.FromMinutes(2), ct);
        }

        var unpinned = NewInstance();

        var appliedWithoutPin = await BuildEngine(provider, inputs).ReconcileInstanceAsync(unpinned);
        _output.WriteLine($"without a pin: action={appliedWithoutPin.Action} reason={appliedWithoutPin.Reason} msg={appliedWithoutPin.Message}");

        try
        {
            unpinned.ReadAttachmentPin().Value.Should().BeNull("nothing pinned the operator network on this row");
            appliedWithoutPin.Reason.Should().NotBe(WorkloadReconcileReason.AttachmentConfigDrifted,
                "with no pin the attachment gate does not hold the workload; only a pin is checked");
            appliedWithoutPin.Reason.Should().NotBe(WorkloadReconcileReason.AttachmentExistenceUnverifiable,
                "with no pin the attachment gate does not hold the workload; only a pin is checked");
            unpinned.AppliedSpecHash.Should().NotBeNull("an unpinned workload is applied, because no pin means no check");
        }
        finally
        {
            await SafeTeardownAsync(provider, WorkloadRef.FromDesiredSpec(DesiredSpecFor(unpinned, inputs)));

            await WaitForPodsGoneAsync(raw, unpinned.Id, TimeSpan.FromMinutes(2), ct);
        }
    }

    private static IWorkloadReconcileEngine BuildEngine(
        IWorkloadProvider provider, WorkloadReconcileInputs inputs)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddWorkloadEngineForTest(configuration);

        services.AddSingleton<IWorkloadReconcileInputsProvider>(new FixedInputsProvider(inputs));
        services.AddSingleton<IDesiredSpecResolver>(new PassthroughResolver());
        services.AddSingleton<IWorkloadProviderRegistry>(
            new SingleProviderRegistry(KubernetesProvider.Id, provider));
        services.AddSingleton<IWorkloadInstanceRepository>(new NoOpInstanceRepository());
        services.AddSingleton<IWorkloadHealthContributor>(new Reeve.Infrastructure.Workloads.Gateway.Observation
            .PresenceHealthContributor(new Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadPresenceReader(
                new NoPresenceStore(),
                NullLogger<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadPresenceReader>.Instance)));
        services.AddSingleton<IWorkloadClock>(new SystemWorkloadClock());
        services.AddSingleton<IWorkloadAuditSink>(new NoWorkloadAuditSink());
        services.AddSingleton<IWorkloadCredentialPort>(new NoCredentialPort());

        return services.BuildServiceProvider().GetRequiredService<IWorkloadReconcileEngine>();
    }

    private static WorkloadInstance NewInstance()
    {
        return WorkloadInstance.Create(
            Guid.NewGuid(), Guid.NewGuid(), ModuleId, WorkloadId, DateTimeOffset.UnixEpoch);
    }

    private static WorkloadReconcileInputs ReconcileInputs(WorkloadManifest manifest, string attachment)
    {
        var operatorValues = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
                WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = attachment,
        };

        return new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest,
            ResolvedParameters = operatorValues,
            Settings = E2eSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = Guid.NewGuid(), SecretName = "reeve-wl-e2e-reconcile" },
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
            InstallationId = "e2e-reconcile",
        };
    }

    private static WorkloadDesiredSpec DesiredSpecFor(WorkloadInstance instance, WorkloadReconcileInputs inputs)
        => WorkloadDesiredSpecFactory.Compute(
            inputs.WorkloadManifest,
            inputs.Settings,
            WorkloadParameterResolver.Resolve(inputs.WorkloadManifest, inputs.ResolvedParameters, inputs.EffectiveProvider),
            inputs.Bootstrap,
            inputs.EffectiveProvider,
            inputs.Namer,
            instance.GroupInstanceId,
            instance.GroupId,
            instance.Id,
            inputs.InstallationId);

    private static WorkloadManifest OperatorNetworkManifest() => new()
    {
        Id = WorkloadId,
        DisplayName = "HostNetwork adapter",
        Image = new WorkloadImage { Ref = WorkloadImageRef, Digest = WorkloadImageDigest },
        Kind = WorkloadKind.Service,
        Network = new WorkloadNetwork
        {
            HostNetwork = true,
            Ports = [new WorkloadPort { Name = "api", Port = 8080, Protocol = "tcp" }],
        },
        Volumes = Array.Empty<WorkloadVolume>(),
        Parameters = Array.Empty<WorkloadParameter>(),
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };

    private static WorkloadOrchestratorSettings E2eSettings()
        => new WorkloadOrchestratorSettings { Provider = KubernetesProvider.Id, AllowUnpinnedImages = true }.WithProvider(
            KubernetesProvider.Id,
            new KubernetesProviderSettings { Namespace = Namespace, AllowUnsupportedOverrides = true });

    private static IWorkloadProvider BuildProvider(string kubeconfigPath)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IWorkloadOrchestratorSettingsService>(_ => _stubSettings);
        services.AddScoped<IWorkloadOrchestratorSecretReader>(_ => _stubSettings);
        services.AddScoped<IWorkloadTokenService>(_ => new InMemoryTokenService());

        var configuration = KubeconfigConfiguration(kubeconfigPath);
        services.AddSingleton<IConfiguration>(configuration);

        services
            .AddReeveWorkloads(configuration)
            .AddEngine()
            .AddKubernetesProvider();

        return services.BuildServiceProvider().GetServices<IWorkloadProvider>()
            .Single(p => p.Provider == KubernetesProvider.Id);
    }

    private static IConfiguration KubeconfigConfiguration(string kubeconfigPath)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workloads:Kubernetes:AllowKubeconfig"] = "true",
                ["Workloads:Kubernetes:KubeconfigPath"] = kubeconfigPath,
            })
            .Build();

    private static IServiceScopeFactory StubScopeFactory()
        => new ServiceCollection()
            .AddSingleton<IWorkloadOrchestratorSettingsService>(_stubSettings)
            .AddSingleton<IWorkloadOrchestratorSecretReader>(_stubSettings)
            .AddSingleton<IWorkloadTokenService>(new InMemoryTokenService())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    private static k8s.Kubernetes RawClient(string kubeconfigPath)
        => new(KubernetesClientConfiguration.BuildConfigFromConfigFile(kubeconfigPath));

    private static CancellationToken TestCt() => new CancellationTokenSource(TimeSpan.FromMinutes(10)).Token;

    private static string LabelSelectorFor(Guid instanceId)
        => $"{WorkloadResourceLabels.InstanceLabelKey}={instanceId:D}";

    private static async Task<V1Pod> WaitForRunningPodAsync(
        k8s.Kubernetes raw, Guid instanceId, TimeSpan timeout, CancellationToken ct)
    {
        var selector = LabelSelectorFor(instanceId);
        var deadline = DateTimeOffset.UtcNow + timeout;
        V1Pod? last = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            var pods = await raw.CoreV1.ListNamespacedPodAsync(
                Namespace, labelSelector: selector, cancellationToken: ct);

            last = pods.Items.FirstOrDefault();
            if (last is not null
                && string.Equals(last.Status?.Phase, "Running", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(last.Status?.PodIP)
                && (last.Metadata.Annotations?.ContainsKey(NetworkStatusAnnotationKey) ?? false))
            {
                return last;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        throw new InvalidOperationException(
            "No Running pod with a Multus network-status annotation appeared for the attached workload within "
            + $"{timeout}. Last observed phase: {last?.Status?.Phase ?? "<no pod>"}.");
    }

    private async Task WaitForPodsGoneAsync(
        k8s.Kubernetes raw, Guid instanceId, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var pods = await raw.CoreV1.ListNamespacedPodAsync(
                Namespace, labelSelector: LabelSelectorFor(instanceId), cancellationToken: ct);
            if (pods.Items.Count == 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        _output.WriteLine($"WARNING: a pod for {instanceId:D} was still present after {timeout} of teardown.");
    }

    private static async Task SafeTeardownAsync(IWorkloadProvider provider, WorkloadRef reference)
    {
        try
        {
            await provider.TeardownAsync(reference, retainVolumes: false, CancellationToken.None);
        }
        catch
        {
        }
    }

    private sealed class FixedInputsProvider(WorkloadReconcileInputs inputs) : IWorkloadReconcileInputsProvider
    {
        public Task<WorkloadReconcileInputsResult> GetInputsAsync(
            WorkloadInstance instance, CancellationToken cancellationToken = default)
            => Task.FromResult(WorkloadReconcileInputsResult.Declared(inputs));
    }

    private sealed class PassthroughResolver : IDesiredSpecResolver
    {
        public Task<WorkloadDesiredSpec> ResolveAsync(
            Guid pluginInstanceId, string workloadId, Func<WorkloadDesiredSpec> computeFresh, CancellationToken cancellationToken)
            => Task.FromResult(computeFresh());
    }

    private sealed class SingleProviderRegistry(WorkloadProviderId kind, IWorkloadProvider provider) : IWorkloadProviderRegistry
    {
        public IWorkloadProvider? TryResolve(WorkloadProviderId p) => p == kind ? provider : null;

        public IWorkloadProvider Resolve(WorkloadProviderId p) => TryResolve(p) ?? throw new WorkloadProviderNotRegisteredException(p);

        public IReadOnlyCollection<WorkloadProviderId> RegisteredProviders => [kind];

        public IReadOnlyCollection<WorkloadProviderDescriptor> Descriptors => [provider.Descriptor];

        public WorkloadProviderDescriptor Describe(WorkloadProviderId p)
            => TryResolve(p)?.Descriptor ?? ShippedWorkloadProviders.Describe(p);
    }

    private sealed class NoOpInstanceRepository : IWorkloadInstanceRepository
    {
        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<WorkloadInstance?>(null);
        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default) => Task.FromResult<WorkloadInstance?>(null);
        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WorkloadInstance>>([]);
        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WorkloadInstance>>([]);
        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WorkloadInstance>>([]);
        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<WorkloadInstanceState, int>>(new Dictionary<WorkloadInstanceState, int>());
        public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoPresenceStore : IWorkloadPresenceStore
    {
        public ValueTask<WorkloadPresenceEntry?> TryGetAsync(Guid instanceId, CancellationToken cancellationToken = default) => ValueTask.FromResult<WorkloadPresenceEntry?>(null);
        public ValueTask UpsertAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<bool> UpsertIfSessionAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
        public ValueTask<bool> TryCreateAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
        public ValueTask<IReadOnlyList<WorkloadPresenceEntry>> GetAllAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<WorkloadPresenceEntry>>([]);
        public ValueTask RemoveAsync(Guid instanceId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<bool> RemoveIfSessionAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class InMemorySettingsService
        : IWorkloadOrchestratorSettingsService, IWorkloadOrchestratorSecretReader
    {
        public async Task<WorkloadOrchestratorSettings> GetDecryptedSettingsAsync(
            CancellationToken cancellationToken = default)
            => (await GetAsync(cancellationToken)).Settings;

        public Task<WorkloadOrchestratorSettingsResponse> GetAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkloadOrchestratorSettingsResponse
            {
                Settings = E2eSettings(),
                EffectiveProvider = KubernetesProvider.Id,
                AutoDetected = false,
                Providers = Array.Empty<WorkloadProviderInfo>(),
            });

        public Task<WorkloadOrchestratorSettingsResponse> UpdateAsync(
            WorkloadOrchestratorSettings settings, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The e2e stub is read-only.");

        public Task<WorkloadProviderProbeResult> TestAsync(
            WorkloadProviderId? requestedProvider, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The e2e stub does not probe.");
    }

    private sealed class InMemoryTokenService : IWorkloadTokenService
    {
        public Task<WorkloadTokenMintResult> MintAsync(
            Guid instanceId, DateTimeOffset? expiresAtUtc = null, CancellationToken cancellationToken = default)
        {
            var raw = $"rwt_{instanceId:N}";
            var info = new WorkloadTokenInfo(Guid.NewGuid(), instanceId, raw[..Math.Min(12, raw.Length)],
                DateTimeOffset.UtcNow, expiresAtUtc, null, true);
            return Task.FromResult(new WorkloadTokenMintResult(raw, info));
        }

        public Task<WorkloadTokenInfo> EnsureSeededTokenAsync(
            Guid instanceId, string rawToken, CancellationToken cancellationToken = default)
            => Task.FromResult(new WorkloadTokenInfo(Guid.NewGuid(), instanceId, "rwt_seed",
                DateTimeOffset.UtcNow, null, null, true));

        public Task<WorkloadTokenInfo?> ResolveAsync(string? rawToken, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadTokenInfo?>(null);

        public Task<WorkloadTokenInfo?> ResolveStrictAsync(string? rawToken, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadTokenInfo?>(null);

        public Task<WorkloadTokenMintResult> RotateAsync(
            Guid instanceId, Guid? actorUserId = null, DateTimeOffset? expiresAtUtc = null,
            CancellationToken cancellationToken = default, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
            => MintAsync(instanceId, expiresAtUtc, cancellationToken);

        public Task<WorkloadTokenRevocationResult> RevokeAllForInstanceAsync(
            Guid instanceId, Guid? actorUserId = null, CancellationToken cancellationToken = default, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
            => Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));

        public Task<WorkloadTokenRevocationResult> RevokeAsync(
            Guid instanceId, Guid tokenId, Guid? actorUserId = null, CancellationToken cancellationToken = default, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
            => Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));

        public Task<IReadOnlyList<WorkloadTokenInfo>> ListForInstanceAsync(
            Guid instanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>(Array.Empty<WorkloadTokenInfo>());

        public Task<IReadOnlyList<WorkloadTokenInfo>> GetNearExpiryAsync(
            DateTimeOffset utcNow, TimeSpan window, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadTokenInfo>>(Array.Empty<WorkloadTokenInfo>());
    }
}
