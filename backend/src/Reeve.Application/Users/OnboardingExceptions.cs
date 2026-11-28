namespace Reeve.Application.Users;

public sealed class OnboardingAlreadyCompletedException()
    : InvalidOperationException("Onboarding is already complete for this account.");
