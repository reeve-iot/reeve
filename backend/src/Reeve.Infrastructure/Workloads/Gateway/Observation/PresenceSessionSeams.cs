using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.HealthGate;
using Reeve.Workloads.Core.Session;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.Domain;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public readonly record struct PresenceRead(WorkloadPresenceEntry? Entry, bool Unavailable)
{
    public static readonly PresenceRead NoSession = new(null, false);

    public static readonly PresenceRead Unreadable = new(null, true);
}

public sealed partial class WorkloadPresenceReader
{
    private readonly IWorkloadPresenceStore presenceStore;
    private readonly ILogger<WorkloadPresenceReader> logger;

    public WorkloadPresenceReader(IWorkloadPresenceStore presenceStore, ILogger<WorkloadPresenceReader> logger)
    {
        this.presenceStore = presenceStore ?? throw new ArgumentNullException(nameof(presenceStore));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<PresenceRead> ReadAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        WorkloadPresenceEntry? entry;
        try
        {
            entry = await presenceStore.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogPresenceReadFaulted(logger, exception, instanceId);
            return PresenceRead.Unreadable;
        }

        return entry is null ? PresenceRead.NoSession : new PresenceRead(entry, false);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Presence read faulted for workload {InstanceId} — reporting the session as unreadable, which pauses the health gate and reports health Unknown rather than offline.")]
    private static partial void LogPresenceReadFaulted(ILogger logger, Exception exception, Guid instanceId);
}

public sealed class PresenceHealthContributor : IWorkloadHealthContributor
{
    private static readonly ProviderReadyHealthContributor ProviderReady = new();

    private readonly WorkloadPresenceReader reader;

    public PresenceHealthContributor(WorkloadPresenceReader reader)
        => this.reader = reader ?? throw new ArgumentNullException(nameof(reader));

    public IReadOnlySet<WorkloadHealthMode> ObservedModes { get; } =
        new[] { ReeveHealthModes.AdapterSession }.ToFrozenSet();

    public async Task<WorkloadHealthContribution> ObserveAsync(
        WorkloadHealthObservation observation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);

        if (!ObservedModes.Contains(observation.HealthMode))
        {
            return await ProviderReady.ObserveAsync(observation, cancellationToken).ConfigureAwait(false);
        }

        var read = await reader.ReadAsync(observation.InstanceId, cancellationToken).ConfigureAwait(false);
        if (read.Unavailable)
        {
            return new WorkloadHealthContribution { Presence = WorkloadHealthEvaluator.Unknown };
        }

        var appVersion = read.Entry?.AppVersion;
        return new WorkloadHealthContribution
        {
            Presence = WorkloadHealthEvaluator.FromDefiniteRead(read.Entry?.SpecHash, observation.DesiredSpecHash),
            RunningVersion = string.IsNullOrWhiteSpace(appVersion) ? null : appVersion,
            RunningVersionIsOlder = WorkloadVersionOrder.IsOlder(appVersion, observation.InstalledGroupVersion),
        };
    }
}

public sealed class PresenceRolloutCertifier : IRolloutCertifier
{
    private readonly WorkloadPresenceReader reader;

    public PresenceRolloutCertifier(WorkloadPresenceReader reader)
        => this.reader = reader ?? throw new ArgumentNullException(nameof(reader));

    public IReadOnlySet<WorkloadHealthMode> RequiredModes { get; } =
        new[] { ReeveHealthModes.AdapterSession }.ToFrozenSet();

    public async Task<SessionEvidence> CertifyAsync(
        SessionCertificationRequest request, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var read = await reader.ReadAsync(request.InstanceId, cancellationToken).ConfigureAwait(false);
        if (read.Unavailable)
        {
            return SessionEvidence.Unavailable;
        }

        return read.Entry is null
            ? SessionEvidence.NoCandidate
            : SessionEvidence.From(
                RolloutCertification.Certify(read.Entry, SessionIdentityExpectation.From(request), nowUtc));
    }

    async Task<RolloutEvidence> IRolloutCertifier.CertifyAsync(
        RolloutCertificationRequest request, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var evidence = await CertifyAsync(
            new SessionCertificationRequest
            {
                InstanceId = request.InstanceId,
                ExpectedSpecHash = request.ExpectedSpecHash,
                ToVersion = request.ToVersion,
                OutgoingSpecHash = request.OutgoingSpecHash,
                CurrentExtensions = request.CurrentExtensions,
                CandidateExtensions = request.CandidateExtensions,
            },
            nowUtc,
            cancellationToken).ConfigureAwait(false);
        return evidence.Evidence switch
        {
            SessionEvidence.Kind.Unavailable => RolloutEvidence.Unavailable,
            SessionEvidence.Kind.NoCandidate => RolloutEvidence.NoCandidate,
            SessionEvidence.Kind.Candidate when evidence.Candidate is { } candidate => RolloutEvidence.From(
                new RolloutCandidate
                {
                    ObservedSinceUtc = candidate.ObservedSinceUtc,
                    Stale = candidate.Stale,
                    IdentityFailure = candidate.IdentityFailure,
                    Detail = candidate.Detail,
                    IsOutgoing = candidate.IsOutgoing,
                }),
            _ => throw new InvalidOperationException($"Unmapped session evidence '{evidence.Evidence}'."),
        };
    }
}

public sealed class PresenceExternalLiveness : IWorkloadExternalLiveness
{
    private readonly WorkloadPresenceReader reader;

    public PresenceExternalLiveness(WorkloadPresenceReader reader)
        => this.reader = reader ?? throw new ArgumentNullException(nameof(reader));

    public async ValueTask<bool> IsLiveAsync(Guid instanceId, CancellationToken cancellationToken = default)
        => (await reader.ReadAsync(instanceId, cancellationToken).ConfigureAwait(false)).Entry is not null;
}

public sealed class PresenceObservedVersionReader : IObservedWorkloadVersionReader
{
    private readonly WorkloadPresenceReader reader;

    public PresenceObservedVersionReader(WorkloadPresenceReader reader)
        => this.reader = reader ?? throw new ArgumentNullException(nameof(reader));

    public async Task<string?> GetObservedAppVersionAsync(
        Guid instanceId, CancellationToken cancellationToken = default)
    {
        var appVersion = (await reader.ReadAsync(instanceId, cancellationToken).ConfigureAwait(false)).Entry?.AppVersion;
        return string.IsNullOrWhiteSpace(appVersion) ? null : appVersion;
    }
}
