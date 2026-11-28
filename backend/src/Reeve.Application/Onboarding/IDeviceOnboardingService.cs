using Reeve.Contracts;

namespace Reeve.Application.Onboarding;

public sealed record OnboardingCaller(Guid PrincipalId, IReadOnlySet<Guid> AuthorizedInstanceIds);

public enum InitiateOnboardingStatus
{
    Created,

    Forbidden,

    TargetUnavailable,

    KindMismatch,
}

public sealed record InitiateOnboardingResult(InitiateOnboardingStatus Status, DeviceOnboardingSessionDto? Session)
{
    public static InitiateOnboardingResult Created(DeviceOnboardingSessionDto session) => new(InitiateOnboardingStatus.Created, session);
    public static InitiateOnboardingResult Forbidden() => new(InitiateOnboardingStatus.Forbidden, null);
    public static InitiateOnboardingResult TargetUnavailable() => new(InitiateOnboardingStatus.TargetUnavailable, null);
    public static InitiateOnboardingResult KindMismatch() => new(InitiateOnboardingStatus.KindMismatch, null);
}

public enum CompleteOnboardingAccess
{
    Ok,

    NotFound,

    Forbidden,
}

public sealed record CompleteOnboardingResult(CompleteOnboardingAccess Access, DeviceOnboardingSessionDto? Session)
{
    public static CompleteOnboardingResult Ok(DeviceOnboardingSessionDto session) => new(CompleteOnboardingAccess.Ok, session);
    public static CompleteOnboardingResult NotFound() => new(CompleteOnboardingAccess.NotFound, null);
    public static CompleteOnboardingResult Forbidden() => new(CompleteOnboardingAccess.Forbidden, null);
}

public enum CancelOnboardingAccess
{
    Cancelled,

    NotFound,

    Forbidden,

    NotCancellable,
}

public sealed record CancelOnboardingResult(CancelOnboardingAccess Access, DeviceOnboardingSessionDto? Session)
{
    public static CancelOnboardingResult Cancelled(DeviceOnboardingSessionDto session) => new(CancelOnboardingAccess.Cancelled, session);
    public static CancelOnboardingResult NotFound() => new(CancelOnboardingAccess.NotFound, null);
    public static CancelOnboardingResult Forbidden() => new(CancelOnboardingAccess.Forbidden, null);
    public static CancelOnboardingResult NotCancellable(DeviceOnboardingSessionDto session) => new(CancelOnboardingAccess.NotCancellable, session);
}

public interface IDeviceOnboardingService
{
    Task<IReadOnlyList<DeviceOnboardingOfferDto>> GetOffersAsync(OnboardingCaller caller, CancellationToken ct = default);

    Task<InitiateOnboardingResult> InitiateAsync(OnboardingCaller caller, InitiateDeviceOnboardingRequest request, CancellationToken ct = default);

    Task<DeviceOnboardingSessionDto?> GetSessionAsync(string sessionId, OnboardingCaller caller, CancellationToken ct = default);

    Task<CompleteOnboardingResult> CompleteAsync(OnboardingCaller caller, CompleteDeviceOnboardingRequest request, CancellationToken ct = default);

    Task<CancelOnboardingResult> CancelAsync(string sessionId, OnboardingCaller caller, CancellationToken ct = default);
}
