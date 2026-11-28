using Reeve.Contracts;

namespace Reeve.Mobile.Core.Services.Onboarding;

public enum OnboardingHandlerPhase
{
    SessionCreated = 1,

    HandingOffToServer = 2,

    FinishingPreviousDevice = 3,
}

public readonly record struct OnboardingHandlerProgress(OnboardingHandlerPhase Phase, string SessionId);

public interface IOnboardingHandler
{
    string Kind { get; }

    Task<string?> StartOnboardingAsync(
        DeviceOnboardingOfferDto offer,
        CancellationToken ct = default,
        IProgress<OnboardingHandlerProgress>? progress = null);

    Task ResumePendingAsync(CancellationToken ct = default) => Task.CompletedTask;
}
