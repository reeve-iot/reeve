using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

internal sealed class NetworkAttachmentRig
{
    public NetworkAttachmentRig(WorkloadProviderId? effectiveProvider = null)
    {
        EffectiveProvider = effectiveProvider ?? KubernetesProvider.Id;
        var provider = new ScriptedProvider(this);
        Registry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns(_ => provider);
        Settings.GetAsync(Arg.Any<CancellationToken>()).Returns(_ => new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = EffectiveProvider,
            AutoDetected = false,
            Providers = [],
        });
    }

    public WorkloadProviderId EffectiveProvider { get; }

    public Func<IReadOnlyList<string>, WorkloadAttachmentExistence> Existence { get; set; } =
        _ => WorkloadAttachmentExistence.Read([]);

    public List<IReadOnlyList<string>> ExistenceReads { get; } = [];

    public IWorkloadProviderRegistry Registry { get; } = Substitute.For<IWorkloadProviderRegistry>();

    public IWorkloadOrchestratorSettingsService Settings { get; } = Substitute.For<IWorkloadOrchestratorSettingsService>();

    public static IAttachmentPinBuilder Builder()
        => new AttachmentPinBuilder();

    public IPinnedNetworkDriftReader DriftReader()
        => new PinnedNetworkDriftReader(Registry, NullLogger<PinnedNetworkDriftReader>.Instance);

    private sealed class ScriptedProvider(NetworkAttachmentRig rig) : IWorkloadProvider
    {
        private readonly IWorkloadProvider inner = Substitute.For<IWorkloadProvider>();

        public WorkloadProviderDescriptor Descriptor => inner.Descriptor;

        public Task<WorkloadApplyResult> ApplyAsync(
            WorkloadDesiredSpec spec,
            IProgress<WorkloadApplyProgress>? progress,
            CancellationToken cancellationToken = default,
            bool forceConflicts = false)
            => inner.ApplyAsync(spec, progress, cancellationToken, forceConflicts);

        public Task TeardownAsync(WorkloadRef reference, bool retainVolumes, CancellationToken cancellationToken = default)
            => inner.TeardownAsync(reference, retainVolumes, cancellationToken);

        public Task SuspendAsync(WorkloadRef reference, CancellationToken cancellationToken = default)
            => inner.SuspendAsync(reference, cancellationToken);

        public Task ResumeAsync(WorkloadRef reference, CancellationToken cancellationToken = default)
            => inner.ResumeAsync(reference, cancellationToken);

        public Task<WorkloadStatus> GetStatusAsync(WorkloadRef reference, CancellationToken cancellationToken = default)
            => inner.GetStatusAsync(reference, cancellationToken);

        public Task<IReadOnlyDictionary<WorkloadRef, WorkloadStatus>> GetStatusesAsync(
            IReadOnlyList<WorkloadRef> references, CancellationToken cancellationToken = default)
            => inner.GetStatusesAsync(references, cancellationToken);

        public Task<WorkloadPreflightResult> PreflightAsync(WorkloadDesiredSpec spec, CancellationToken cancellationToken = default)
            => inner.PreflightAsync(spec, cancellationToken);

        public Task<WorkloadLogs> GetRecentLogsAsync(
            WorkloadRef reference, int tailLines, bool previousContainer, CancellationToken cancellationToken = default)
            => inner.GetRecentLogsAsync(reference, tailLines, previousContainer, cancellationToken);

        public Task<WorkloadLogs> GetRecentLogsAsync(
            WorkloadRef reference, int tailLines, bool previousContainer, string? replica, CancellationToken cancellationToken = default)
            => inner.GetRecentLogsAsync(reference, tailLines, previousContainer, replica, cancellationToken);

        public Task<WorkloadAttachmentExistence> GetAttachmentExistenceAsync(
            IReadOnlyList<string> attachments, CancellationToken cancellationToken = default)
        {
            rig.ExistenceReads.Add(attachments);
            return Task.FromResult(rig.Existence(attachments));
        }
    }
}
