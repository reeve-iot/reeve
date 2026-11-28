using Reeve.Domain.Entities;

namespace Reeve.Application.Onboarding;

public interface IOnboardingSessionStore
{
    Task<OnboardingSession> CreateAsync(
        Guid principalId,
        string kind,
        Guid pluginInstanceId,
        CancellationToken cancellationToken = default);

    Task<OnboardingSession?> GetAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default);

    Task<OnboardingSession?> GetForSystemAsync(string sessionId, CancellationToken cancellationToken = default);

    Task BeginCommissioningAsync(string sessionId, CancellationToken cancellationToken = default);

    Task ReopenForRetryAsync(string sessionId, CancellationToken cancellationToken = default);

    Task TouchAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default);

    Task CancelAsync(string sessionId, CancellationToken cancellationToken = default);

    Task RecordCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default);

    Task ReclaimForCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default);

    Task SucceedAsync(string sessionId, string deviceRef, CancellationToken cancellationToken = default);

    Task<OnboardingSession?> FindCommissionedForDeviceAsync(Guid pluginInstanceId, string deviceExternalId, CancellationToken cancellationToken = default);

    Task FailAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default);

    Task EscalateRetryableFailureToTerminalAsync(string sessionId, string reason, CancellationToken cancellationToken = default);

    Task<bool> FailIfPendingAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default);

    Task<int> ExpireIdlePendingAsync(CancellationToken cancellationToken = default);

    Task<int> TimeOutStuckCommissioningAsync(CancellationToken cancellationToken = default);

    Task<int> TimeOutUncorrelatedCommissioningAsync(CancellationToken cancellationToken = default);

    Task<int> PurgeTerminalAsync(CancellationToken cancellationToken = default);
}
