namespace Reeve.PluginAbstractions.Onboarding;

/// <summary>Device-onboarding capability seam: implement on the LIVE <see cref="IReevePlugin"/> instance,
/// never on <see cref="IPluginFactory"/> — that runtime-type check is what makes a plugin offerable.</summary>
public interface IDeviceOnboardingProvider
{
    /// <summary>Onboarding kind, transmitted and persisted as a WIRE STRING (e.g. <c>"matter"</c>),
    /// never as a numeric ordinal.</summary>
    string OnboardingKind { get; }

    /// <summary>Human-readable name for this onboarding flow, shown in the onboarding UI.</summary>
    string DisplayName { get; }

    /// <summary>The <see cref="OnboardingContext"/> for the onboarding flow; its Thread dataset embeds the network
    /// key. Re-called at the commission and never stored, so it MUST be idempotent: READ, never mint or rotate.</summary>
    Task<OnboardingContext> GetContextAsync(CancellationToken ct);

    /// <summary>Completes onboarding and returns the commissioned node. Does NOT create a Reeve device
    /// row — device-sync owns that.</summary>
    Task<CommissionResult> CompleteOnboardingAsync(
        OnboardingResult result, OnboardingContext context, CancellationToken ct);
}
