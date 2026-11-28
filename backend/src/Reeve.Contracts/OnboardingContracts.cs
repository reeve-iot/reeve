using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <param name="HomeAlreadyConfigured">True when another household member already set up shared home
/// settings (name, timezone) — the wizard should render those fields read-only.</param>
public sealed record OnboardingStatusResponse(
    bool ShouldShow,
    string SuggestedTimezone,
    string SuggestedLocale,
    string SuggestedCurrency,
    bool HomeAlreadyConfigured = false);

public sealed record CompleteOnboardingRequest(
    [StringLength(200)] string? HomeName,
    [StringLength(256)] [NoControlCharacters] string Timezone,
    [StringLength(256)] [NoControlCharacters] string Locale,
    [StringLength(256)] [NoControlCharacters] string Currency,
    [StringLength(200)] string? FirstRoomName,
    bool ChoseDemo);

/// <summary>Result of completing onboarding, which never waits for demo content. DemoStatus is "queued" (a demo
/// content run was started, followed through <paramref name="DemoSeed"/>) or "skipped".</summary>
public sealed record CompleteOnboardingResponse(bool DemoRequested, string DemoStatus, DemoContentSeedStatusResponse? DemoSeed = null);

/// <summary>The wire values of <see cref="DemoContentSeedStatusResponse.State"/>.</summary>
public static class DemoContentSeedStates
{
    /// <summary>No run is known under this id: never started, or older than the run records are kept.</summary>
    public const string None = "none";
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
}

/// <summary>One background demo-content run, readable from any replica. <paramref name="Outcome"/> and
/// <paramref name="Detail"/> are set once the run has ended; Outcome "preflightFailed" means the workload settings need a change.</summary>
public sealed record DemoContentSeedStatusResponse(
    string? RunId,
    string State,
    string? Outcome = null,
    string? Detail = null,
    int DeviceCount = 0);

/// <summary>Whether demo content can be deployed here. When <paramref name="Ready"/> is false, <paramref name="Reason"/>
/// is the workload preflight's own finding, which the workload settings fix.</summary>
public sealed record DemoContentPreflightResponse(bool Ready, string? Reason = null);
